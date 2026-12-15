#!/usr/bin/env python3
"""
Persistent local open-source neural OCR worker (RapidOCR / PP-OCRv4 ONNX) for GameTranslator.
Protocol (UTF-8 JSON lines over stdin/stdout):
  Startup -> stdout: {"ready": true, "engine": "rapidocr"}  (or {"ready": false, "error": "..."})
  Request -> stdin : {"png_b64": "<base64 PNG>"}
  Reply   -> stdout: {"lines": ["..."]}  (or {"lines": [], "error": "..."})
"""
import base64
import io
import json
import sys

def emit(obj):
    sys.stdout.write(json.dumps(obj, ensure_ascii=False) + "\n")
    sys.stdout.flush()

def main():
    try:
        from rapidocr_onnxruntime import RapidOCR
        import numpy as np
        from PIL import Image
    except Exception as e:
        emit({"ready": False, "error": f"import failed: {e}"})
        return 1

    try:
        engine = RapidOCR()
    except Exception as e:
        emit({"ready": False, "error": f"RapidOCR init failed: {e}"})
        return 1

    emit({"ready": True, "engine": "rapidocr"})

    for raw in sys.stdin:
        raw = raw.strip()
        if not raw:
            continue
        try:
            req = json.loads(raw)
            if req.get("cmd") == "quit":
                break
            b64 = req.get("png_b64", "")
            if not b64:
                emit({"lines": []})
                continue
            img_bytes = base64.b64decode(b64)
            img = Image.open(io.BytesIO(img_bytes)).convert("RGB")
            arr = np.array(img)
            result, _ = engine(arr)
            lines = []
            if result:
                # Sort top-to-bottom, left-to-right by box center y/x
                def sort_key(item):
                    box = item[0]
                    ys = [pt[1] for pt in box]
                    xs = [pt[0] for pt in box]
                    return (int(min(ys) // 12), min(xs))
                for item in sorted(result, key=sort_key):
                    txt = str(item[1]).strip()
                    if txt:
                        lines.append(txt)
            emit({"lines": lines})
        except Exception as e:
            emit({"lines": [], "error": str(e)})
    return 0

if __name__ == "__main__":
    sys.exit(main())
