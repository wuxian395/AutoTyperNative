"""PaddleOCR bridge for AutoTyperNative.

Usage: python paddle_ocr_bridge.py <models_dir> <image_path>
Prints recognized text (one line per text line) to stdout; all logs go to stderr.

Strategy:
  - lang='en' by default (override with AUTOTYPER_OCR_LANG).
  - If <models_dir>/en/det|rec|cls exists, use that local English model.
  - Else if lang != 'en', use the bundled <models_dir>/det|rec|cls.
  - Else pass NO model dir and let PaddleOCR fetch the official English model
    (avoids forcing a Chinese rec model onto English text).
  - Text boxes are sorted by (y, x); UI-wrapped words are merged using the
    measured right edge so only full-width lines are treated as wrapped.
"""
import contextlib
import os
import sys

APP_BASE = os.path.dirname(os.path.abspath(__file__))

# If the next line starts with one of these words, the previous line is a
# complete sentence fragment: join with a space instead of concatenating.
CONTINUATION_STARTERS = (
    "and ", "but ", "or ", "then ", "so ", "because ", "before ", "after ",
    "when ", "while ", "if ", "for ", "as ", "i ", "we ", "you ", "he ",
    "she ", "it ", "they ", "my ", "your ", "his ", "her ", "our ", "their ",
    "the ", "a ", "an ", "this ", "that ", "these ", "those ", "there ",
    "here ", "what ", "which ", "who ", "how ", "why ", "where ", "not ",
    "to ", "in ", "on ", "at ", "by ", "with ", "from ", "of ", "about ",
)

# A line whose right edge reaches this fraction of the widest line is treated
# as a full-width (wrapped) line.
FULL_WIDTH_RATIO = 0.75

# Lines ending with these marks are complete sentences and never swallow the
# next line.
SENTENCE_END = ".!?;:\uff0c\u3002\uff01\uff1f\uff1b\uff1a"


def configure_env():
    for path in (
        os.path.join(APP_BASE, "paddle", "libs"),
        os.path.join(APP_BASE, "paddle"),
        APP_BASE,
    ):
        if os.path.isdir(path):
            os.environ["PATH"] = path + os.pathsep + os.environ.get("PATH", "")
    os.environ.setdefault("CUDA_VISIBLE_DEVICES", "-1")
    os.environ.setdefault("FLAGS_use_gpu", "0")
    # Paddle C++/glog 的日志等级（2 = 只保留 ERROR）。
    # 与下面的 fd 重定向双保险：即使 dup2 在某些 Windows 静态 CRT 场景下不生效，
    # oneDNN 的 "ReduceMeanCheckIfOneDNNSupport" 之类的 WARNING 也会被压掉。
    os.environ.setdefault("GLOG_minloglevel", "2")
    os.environ.setdefault("FLAGS_minloglevel", "2")
    os.environ.setdefault("FLAGS_logtostderr", "1")


def group_lines(items, y_tolerance=12.0):
    """Group boxes into visual lines by Y, sort each line by X.

    items: list of (y_center, x_left, x_right, text)
    returns: list of {"text": str, "left": float, "right": float}
    """
    items = sorted(items, key=lambda t: t[0])
    groups = []
    current = []
    current_y = None
    for y, x, right, text in items:
        if current_y is None or abs(y - current_y) <= y_tolerance:
            current.append((x, right, text))
            current_y = y if current_y is None else (current_y * (len(current) - 1) + y) / len(current)
        else:
            groups.append(current)
            current = [(x, right, text)]
            current_y = y
    if current:
        groups.append(current)

    lines = []
    for group in groups:
        group.sort(key=lambda t: t[0])
        lines.append({
            "text": " ".join(t[2] for t in group),
            "left": group[0][0],
            "right": max(t[1] for t in group),
        })
    return lines


def _is_ascii_letter(ch):
    return ch.isascii() and ch.isalpha()


def merge_wrapped_lines(lines):
    """Merge words split by UI width limits: 'windo' + 'W and' -> 'window and'.

    Only a full-width previous line may swallow the next line, so short lines
    such as 'and a cup of tea' followed by 'I ch' stay separate.
    """
    if not lines:
        return []

    # 用 90 分位而非绝对最大值：个别超长行不会把满行阈值整体抬高，
    # 导致其余正常行永远判定为“非满行”。
    rights = sorted(item["right"] for item in lines)
    idx = min(len(rights) - 1, int(len(rights) * 0.9))
    max_right = rights[idx]
    if max_right <= 0:
        max_right = 1.0

    merged = []
    for item in lines:
        text = item["text"].strip()
        if not text:
            continue
        if not merged:
            merged.append({"text": text, "right": item["right"]})
            continue

        prev = merged[-1]
        tail = prev["text"][-1] if prev["text"] else ""
        joined = False

        if tail and _is_ascii_letter(tail) and text[0].isascii():
            lower = text.lower()
            # 满行 = 右边缘接近版面右界，且上一行不以句末标点收尾
            prev_full = (prev["right"] >= max_right * FULL_WIDTH_RATIO
                         and tail not in SENTENCE_END)
            words = text.split()
            first_token = words[0] if words else ""

            if text[0].islower():
                is_starter = any(lower.startswith(s) for s in CONTINUATION_STARTERS)
                if is_starter and not prev_full:
                    # 新句子片段（上一行不是满行）→ 空格连接
                    merged[-1]["text"] = prev["text"] + " " + text
                    merged[-1]["right"] = max(prev["right"], item["right"])
                    continue
                joined = True
            elif text[0].isupper() and prev_full and len(first_token) == 1:
                # OCR often uppercases the wrapped tail: 'windo' + 'W and'
                text = text[0].lower() + text[1:]
                joined = True

        if joined:
            merged[-1]["text"] = prev["text"] + text
            merged[-1]["right"] = max(prev["right"], item["right"])
        else:
            merged.append({"text": text, "right": item["right"]})

    return [m["text"] for m in merged]


def build_ocr_kwargs(models_dir, lang):
    kwargs = {
        "lang": lang,
        "engine": "paddle",
        "use_doc_orientation_classify": True,
        "use_doc_unwarping": False,
        "use_textline_orientation": False,
    }

    en_dir = os.path.join(models_dir, "en")
    en_parts = {
        "text_detection_model_dir": os.path.join(en_dir, "det"),
        "text_recognition_model_dir": os.path.join(en_dir, "rec"),
        "doc_orientation_classify_model_dir": os.path.join(en_dir, "cls"),
    }
    if all(os.path.isdir(p) for p in en_parts.values()):
        kwargs.update(en_parts)
        return kwargs

    if lang != "en":
        base_parts = {
            "text_detection_model_dir": os.path.join(models_dir, "det"),
            "text_recognition_model_dir": os.path.join(models_dir, "rec"),
            "doc_orientation_classify_model_dir": os.path.join(models_dir, "cls"),
        }
        for name, path in base_parts.items():
            if not os.path.isdir(path):
                raise FileNotFoundError("未找到内置模型目录：%s" % path)
        kwargs.update(base_parts)

    # lang == 'en' without local English models: no *_model_dir passed so
    # PaddleOCR downloads/uses the official English model instead of
    # forcing the bundled (likely Chinese) recognition model.
    return kwargs


def main(models_dir, image_path):
    configure_env()

    texts = []

    # Paddle 的 C++ 推理层（oneDNN / glog）不经过 Python 的 sys.stdout，
    # 而是直接写操作系统的 fd 1，所以 contextlib.redirect_stdout 拦不住。
    # 在 OS 层把 fd 1 临时指向 fd 2，让这些日志全部落到 stderr。
    saved_stdout_fd = None
    try:
        saved_stdout_fd = os.dup(1)
        os.dup2(2, 1)
    except OSError:
        saved_stdout_fd = None  # 重定向失败时退回原行为，不影响主流程

    try:
        lang = os.environ.get("AUTOTYPER_OCR_LANG", "en").strip().lower() or "en"
        kwargs = build_ocr_kwargs(models_dir, lang)

        with contextlib.redirect_stdout(sys.stderr):
            import numpy as np
            from PIL import Image
            from paddleocr import PaddleOCR

            image = np.array(Image.open(image_path).convert("RGB"))
            ocr = PaddleOCR(**kwargs)
            results = ocr.predict(image)

        if results:
            res = results[0]
            rec_texts = list(res.get("rec_texts", []))
            rec_polys = res.get("rec_polys", None)

            if rec_texts and rec_polys is not None and len(rec_texts) == len(rec_polys):
                boxes = []
                for i, txt in enumerate(rec_texts):
                    poly = rec_polys[i]
                    try:
                        ys = [float(p[1]) for p in poly]
                        xs = [float(p[0]) for p in poly]
                        y = sum(ys) / len(ys)
                        x = min(xs)
                        right = max(xs)
                    except Exception:
                        y, x, right = float(i), 0.0, 0.0
                    boxes.append((y, x, right, txt))
                texts = merge_wrapped_lines(group_lines(boxes))
            else:
                texts = merge_wrapped_lines(
                    [{"text": t, "left": 0.0, "right": 0.0} for t in rec_texts]
                )
    finally:
        # 无论如何都要把 fd 1 还原，否则结果会写进 stderr
        if saved_stdout_fd is not None:
            try:
                sys.stdout.flush()
                sys.stderr.flush()
            except Exception:
                pass
            try:
                os.dup2(saved_stdout_fd, 1)
            finally:
                os.close(saved_stdout_fd)

    sys.stdout.write("\n".join(texts))
    sys.stdout.flush()
    return 0


if __name__ == "__main__":
    if len(sys.argv) < 3:
        print("usage: paddle_ocr_bridge.py <models_dir> <image_path>", file=sys.stderr)
        sys.exit(2)
    try:
        sys.exit(main(sys.argv[1], sys.argv[2]))
    except Exception as exc:
        print(str(exc), file=sys.stderr)
        sys.exit(1)
