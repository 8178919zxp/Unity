"""WAV RIFF 边界修复专用测试夹具（生成到归档目录下的 wav-boundary，基线写入 baselines，不触碰其他夹具）。"""
import hashlib
import json
import struct
from pathlib import Path

OUT = Path(__file__).resolve().parent.parent / "wav-boundary"
OUT.mkdir(parents=True, exist_ok=True)


def fmt_chunk(sample_rate=44100, channels=1, bits=16):
    block_align = channels * max(1, bits // 8)
    byte_rate = sample_rate * block_align
    body = struct.pack("<HHIIHH", 1, channels, sample_rate, byte_rate, block_align, bits)
    return b"fmt " + struct.pack("<I", len(body)) + body


def data_chunk(payload, declared_size=None, pad=True):
    size = len(payload) if declared_size is None else declared_size
    out = b"data" + struct.pack("<I", size) + payload
    if pad and len(payload) % 2 == 1:
        out += b"\x00"
    return out


def riff(chunks, riff_size=None, trailing=b""):
    size = (4 + len(chunks)) if riff_size is None else riff_size
    return b"RIFF" + struct.pack("<I", size) + b"WAVE" + chunks + trailing


def write(name, blob):
    (OUT / name).write_bytes(blob)


fmt_16 = fmt_chunk(44100, 1, 16)
fmt_8 = fmt_chunk(8000, 1, 8)
pcm16_01 = b"\x00\x00" * 4410      # 0.1s @44100 mono 16bit = 8820 bytes
pcm8_odd = bytes([128] * 21)       # 21 bytes @8000 mono 8bit (odd)
garbage = b"ID3-GARBAGE-OUTSIDE-RIFF" + bytes(range(64))

# 1) 合法 WAV，RIFF 外存在明显垃圾（甚至伪造一个巨大 JUNK chunk 头）→ 仍应 Ready
write("wav_valid_trailing_garbage_outside_riff.wav",
      riff(fmt_16 + data_chunk(pcm16_01),
           trailing=b"JUNK" + struct.pack("<I", 0xFFFFFF00) + garbage))

# 2) 合法 WAV，末尾奇数 data 块缺少补齐字节，RIFF 后跟尾随垃圾 → 容忍缺补齐且忽略尾随
write("wav_odd_nopad_trailing_outside_riff.wav",
      riff(fmt_8 + data_chunk(pcm8_odd, pad=False), trailing=garbage))

# 3) 合法 WAV，data 后含标准补齐字节，RIFF 后跟尾随垃圾 → Ready
write("wav_odd_padded_trailing_outside_riff.wav",
      riff(fmt_8 + data_chunk(pcm8_odd, pad=True), trailing=garbage))

# 4) 合法 WAV，RIFF 内 data 之后还有 LIST/INFO 块 → 应正常 Ready
list_payload = b"INFO" + b"ISFT" + struct.pack("<I", 6) + b"test\x00\x00"
list_chunk = b"LIST" + struct.pack("<I", len(list_payload)) + list_payload
write("wav_valid_list_after_data.wav", riff(fmt_16 + data_chunk(pcm16_01) + list_chunk))

# 5) 畸形：data 声明 200 字节，但 RIFF 只覆盖 100 字节，另外 100 字节在 RIFF 外（文件内）→ 必须拒绝
chunks = fmt_16 + b"data" + struct.pack("<I", 200) + b"\x00" * 100
write("wav_data_crosses_riff_end.wav",
      riff(chunks, trailing=b"\x00" * 100))

# 6) 畸形：RIFF 只包含 fmt，整个 data 块位于 RIFF 结束位置之后 → 必须拒绝
write("wav_data_outside_riff.wav",
      riff(fmt_16, trailing=data_chunk(pcm16_01)))

# 7) 畸形：RIFF 内末尾只有 4 字节残缺 chunk 头，其余 8 字节在 RIFF 外 → 必须拒绝
write("wav_partial_chunk_header_at_riff_end.wav",
      riff(fmt_16 + b"JUNK", trailing=b"\x00" * 12))

# 8) 畸形：RIFF 声明长度小于 WAVE 标识所需的最小值 4 → 必须拒绝（即使后面拼了合法块）
write("wav_riff_size_too_small.wav",
      riff(fmt_16 + data_chunk(pcm16_01), riff_size=2))

hashes = {}
for p in sorted(OUT.glob("*.wav")):
    b = p.read_bytes()
    hashes[p.name] = {"size": len(b), "sha256": hashlib.sha256(b).hexdigest()}
res = Path(__file__).resolve().parent.parent / "baselines"
res.mkdir(parents=True, exist_ok=True)
(res / "hashes-wav-boundary-before.json").write_text(json.dumps(hashes, ensure_ascii=False, indent=2), encoding="utf-8")
for k, v in hashes.items():
    print(f"{k}: {v['size']} bytes {v['sha256'][:16]}")
