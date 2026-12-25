#!/usr/bin/env python3
"""生成「汉字 -> sherpa-onnx ppinyin 音素」映射表，供小豆在程序内自动合成自定义唤醒词的关键词文件。

用法:
    pip install pypinyin sherpa-onnx
    python tools/gen_pinyin_table.py
输出:
    src/AuraAssistant.Core/Resources/pinyin_ppinyin.txt   (字<TAB>音素 音素 ...)
说明:
    1. 多音字默认取常用读音（与 sherpa_onnx.text2token 的 ppinyin 规则一致）。
    2. tokens.txt 是唤醒模型自带的音素表，不同模型可能需要重新生成此表。
"""
import os
import sys
import time

from pypinyin import pinyin_dict
from sherpa_onnx import text2token

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TOKENS = os.path.join(ROOT, "models", "kws", "tokens.txt")
OUT = os.path.join(ROOT, "src", "AuraAssistant.Core", "Resources", "pinyin_ppinyin.txt")


def main() -> int:
    if not os.path.exists(TOKENS):
        print("找不到 tokens.txt:", TOKENS)
        return 1
    chars = [chr(cp) for cp in pinyin_dict.pinyin_dict.keys() if 0x4E00 <= cp <= 0x9FFF]
    chars.sort()
    start = time.time()
    rows = []
    skipped = 0
    for ch in chars:
        try:
            r = text2token(ch, tokens=TOKENS, tokens_type="ppinyin")
        except Exception:
            skipped += 1
            continue
        toks = [t for part in r for t in part]
        if not toks:
            skipped += 1
            continue
        rows.append(ch + "\t" + " ".join(toks))
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(rows) + "\n")
    print(f"生成 {len(rows)} 个汉字（跳过 {skipped}），耗时 {time.time() - start:.1f}s -> {OUT}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
