"""生成第四步读取器测试夹具（真实二进制 WAV/PNG/JPEG/BMP 与畸形样例，输出到归档根目录，依赖 Pillow）。"""
import json
import shutil
import struct
from pathlib import Path

from PIL import Image

BASE = Path(__file__).resolve().parent.parent
BASE.mkdir(parents=True, exist_ok=True)


def make_wav(
    name,
    fmt_tag=1,
    channels=1,
    sample_rate=44100,
    bits=16,
    data=b"\x00" * 4410,
    block_align=None,
    byte_rate=None,
    extensible_subformat=None,
    include_fmt=True,
    include_data=True,
    data_size_override=None,
    riff_size_override=None,
    chunk_pad=True,
):
    if block_align is None:
        block_align = channels * max(1, bits // 8)
    if byte_rate is None:
        byte_rate = sample_rate * block_align
    chunks = b""
    if include_fmt:
        if extensible_subformat is not None:
            sub = extensible_subformat
            guid = bytes([sub & 0xFF, (sub >> 8) & 0xFF, 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71])
            fmt_body = struct.pack(
                "<HHIIHHHHI",
                0xFFFE, channels, sample_rate, byte_rate, block_align, bits,
                22, bits, 0x3,
            ) + guid
            chunks += b"fmt " + struct.pack("<I", len(fmt_body)) + fmt_body
        else:
            fmt_body = struct.pack("<HHIIHH", fmt_tag, channels, sample_rate, byte_rate, block_align, bits)
            chunks += b"fmt " + struct.pack("<I", len(fmt_body)) + fmt_body
    if include_data:
        dsize = len(data) if data_size_override is None else data_size_override
        chunks += b"data" + struct.pack("<I", dsize) + data
        if chunk_pad and len(data) % 2 == 1:
            chunks += b"\x00"
    riff_size = (4 + len(chunks)) if riff_size_override is None else riff_size_override
    blob = b"RIFF" + struct.pack("<I", riff_size) + b"WAVE" + chunks
    p = BASE / name
    p.write_bytes(blob)
    return p


def pcm_bytes(samples, channels=1, bits=16):
    if bits == 8:
        return bytes([128] * samples * channels)
    if bits == 16:
        return b"\x00\x00" * samples * channels
    if bits == 24:
        return b"\x00\x00\x00" * samples * channels
    if bits == 32:
        return b"\x00\x00\x00\x00" * samples * channels
    raise ValueError(bits)


# ---------------- 合法 WAV ----------------
# PCM 16-bit 单声道 44100Hz，0.25s
make_wav("wav_pcm16_mono_44100.wav", fmt_tag=1, channels=1, sample_rate=44100, bits=16,
         data=pcm_bytes(11025, 1, 16))
# PCM 8-bit 立体声 22050Hz，0.1s（2250 帧 × 2 声道，数据长度 4500，偶数）
make_wav("wav_pcm8_stereo_22050.wav", fmt_tag=1, channels=2, sample_rate=22050, bits=8,
         data=bytes([128] * (2250 * 2)))
# PCM 8-bit 单声道，数据长度 21（奇数，带补齐字节）
make_wav("wav_pcm8_odd_padded.wav", fmt_tag=1, channels=1, sample_rate=8000, bits=8,
         data=bytes([128] * 21), chunk_pad=True)
# PCM 8-bit 单声道，数据长度 21 但末尾缺少补齐字节（测试容忍）
make_wav("wav_pcm8_odd_nopad.wav", fmt_tag=1, channels=1, sample_rate=8000, bits=8,
         data=bytes([128] * 21), chunk_pad=False, riff_size_override=None)
# PCM 24-bit 立体声 48000Hz，0.05s（2400 帧）
make_wav("wav_pcm24_stereo_48000.wav", fmt_tag=1, channels=2, sample_rate=48000, bits=24,
         data=pcm_bytes(2400, 2, 24))
# IEEE Float 32-bit 立体声 48000Hz，0.1s（4800 帧 × 2 声道 × 4 字节 = 38400）
make_wav("wav_float32_stereo_48000.wav", fmt_tag=3, channels=2, sample_rate=48000, bits=32,
         data=struct.pack("<f", 0.1) * (4800 * 2))
# IEEE Float 64-bit 单声道 96000Hz，0.02s（1920 帧 × 8 字节 = 15360）
make_wav("wav_float64_mono_96000.wav", fmt_tag=3, channels=1, sample_rate=96000, bits=64,
         data=struct.pack("<d", 0.1) * 1920)
# WAVE_FORMAT_EXTENSIBLE：PCM 子格式，2 声道 44100 16bit，0.1s
make_wav("wav_extensible_pcm16.wav", channels=2, sample_rate=44100, bits=16,
         extensible_subformat=1, data=pcm_bytes(4410, 2, 16))
# WAVE_FORMAT_EXTENSIBLE：IEEE Float 子格式，2 声道 48000 32bit，0.05s
make_wav("wav_extensible_float32.wav", channels=2, sample_rate=48000, bits=32,
         extensible_subformat=3, data=struct.pack("<f", 0.1) * (2400 * 2))

# ---------------- 异常/边界 WAV ----------------
# 空文件
(BASE / "wav_empty.wav").write_bytes(b"")
# 截断：仅 10 字节
(BASE / "wav_truncated_tiny.wav").write_bytes(b"RIFF\x24\x00\x00\x00WA")
# 截断：完整文件截掉一半（RIFF 长度仍大于文件，触发 RIFF 越界检查）
full = make_wav("wav_tmp_full.wav", fmt_tag=1, channels=1, sample_rate=44100, bits=16, data=pcm_bytes(11025, 1, 16))
blob = full.read_bytes()
(BASE / "wav_truncated_half.wav").write_bytes(blob[: len(blob) // 2])
full.unlink()
# 截断 data 块但不改 RIFF 长度：先构造 data 声明 20000 但实际只有 100 字节的数据（RIFF 长度与实际文件一致）
data_real = b"\x00" * 100
chunks = b"fmt " + struct.pack("<IHHIIHH", 16, 1, 1, 44100, 88200, 2, 16) + b"data" + struct.pack("<I", 20000) + data_real
(BASE / "wav_data_overrun.wav").write_bytes(b"RIFF" + struct.pack("<I", 4 + len(chunks)) + b"WAVE" + chunks)
# 缺少 fmt 块
make_wav("wav_missing_fmt.wav", include_fmt=False, data=b"\x00\x00" * 100)
# 缺少 data 块
make_wav("wav_missing_data.wav", include_data=False)
# 异常 ByteRate = 0
make_wav("wav_byterate_zero.wav", fmt_tag=1, channels=1, sample_rate=44100, bits=16,
         byte_rate=0, data=pcm_bytes(4410, 1, 16))
# 异常 ByteRate = 错误值
make_wav("wav_byterate_wrong.wav", fmt_tag=1, channels=2, sample_rate=48000, bits=16,
         byte_rate=12345, data=pcm_bytes(2400, 2, 16))
# BlockAlign 与声道/位深不一致
make_wav("wav_blockalign_wrong.wav", fmt_tag=1, channels=2, sample_rate=44100, bits=16,
         block_align=3, byte_rate=132300, data=pcm_bytes(100, 2, 16))
# 不支持的压缩编码：ADPCM (格式码 2)
make_wav("wav_adpcm_unsupported.wav", fmt_tag=2, channels=1, sample_rate=22050, bits=4,
         block_align=256, byte_rate=4055, data=b"\x00" * 512)
# 不支持的扩展子格式（subformat 2）
make_wav("wav_extensible_bad_subformat.wav", channels=1, sample_rate=44100, bits=16,
         extensible_subformat=2, data=pcm_bytes(100, 1, 16))
# 非 WAV 内容但扩展名正确
(BASE / "wav_not_riff.wav").write_bytes(b"NOT-A-WAV-FILE-CONTENT" * 4)
# 其他音频格式（仅基础信息）
(BASE / "audio_dummy.mp3").write_bytes(b"ID3" + b"\x00" * 64)
(BASE / "audio_dummy.ogg").write_bytes(b"OggS" + b"\x00" * 64)
(BASE / "audio_dummy.flac").write_bytes(b"fLaC" + b"\x00" * 64)

# ---------------- 图片 ----------------
Image.new("RGB", (640, 360), (40, 120, 200)).save(BASE / "img_png_640x360.png")
Image.new("RGB", (800, 600), (200, 80, 60)).save(BASE / "img_jpg_progressive.jpg", progressive=True, quality=80)
Image.new("RGB", (320, 200), (60, 200, 120)).save(BASE / "img_bmp_320x200.bmp")
shutil.copyfile(BASE / "img_png_640x360.png", BASE / "img_png_640x360.jpeg.png")  # 留作扩展名边界不用

# 自顶向下 BMP（负高度 -30，宽 48）
w, h = 48, 30
row = w * 3
row_pad = (row + 3) & ~3
pixels = b"\x00" * (row_pad * h)
bfheader = b"BM" + struct.pack("<IHHI", 54 + len(pixels), 0, 0, 54)
biheader = struct.pack("<IiiHHIIiiII", 40, w, -h, 1, 24, 0, len(pixels), 0, 0, 0, 0)
(BASE / "img_bmp_topdown_48x30.bmp").write_bytes(bfheader + biheader + pixels)

# OS/2 BITMAPCOREHEADER（12 字节 DIB，宽 20 高 10）
w, h = 20, 10
pixels = b"\x00" * (w * 3 * h)
bfheader = b"BM" + struct.pack("<IHHI", 14 + 12 + len(pixels), 0, 0, 26)
core = struct.pack("<IHHHH", 12, w, h, 1, 24)
(BASE / "img_bmp_core_20x10.bmp").write_bytes(bfheader + core + pixels)

# 损坏 / 截断图片
(BASE / "bad_sig.png").write_bytes(b"this is not a png file" * 3)
valid_png = (BASE / "img_png_640x360.png").read_bytes()
(BASE / "png_truncated.png").write_bytes(valid_png[:20])
(BASE / "png_bad_ihdr.png").write_bytes(b"\x89PNG\r\n\x1a\n" + struct.pack(">I", 13) + b"IDAT" + b"\x00" * 20)
(BASE / "bad_sig.jpg").write_bytes(b"\x00\x00notjpeg" * 3)
(BASE / "jpg_truncated_segment.jpg").write_bytes(b"\xFF\xD8\xFF\xE0\x00\x10JFIF\x00")
(BASE / "jpg_no_sof.jpg").write_bytes(b"\xFF\xD8\xFF\xE0\x00\x02\xFF\xD9")
(BASE / "bad_sig.bmp").write_bytes(b"XX" + b"\x00" * 60)
(BASE / "bmp_truncated.bmp").write_bytes(b"BM" + b"\x00" * 15)

# 模型与天空盒
(BASE / "model_sample.fbx").write_bytes(b"FBX-HEADER-TEST" + b"\x00" * 128)
(BASE / "model_sample.obj").write_bytes(b"v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n")
(BASE / "model_empty.fbx").write_bytes(b"")
(BASE / "skybox_face_test.png").write_bytes(valid_png)
(BASE / "unsupported_note.txt").write_text("unsupported", encoding="utf-8")

# 清理临时文件 img_png_640x360.jpeg.png（只是复制测试，删除避免混淆）
(BASE / "img_png_640x360.jpeg.png").unlink(missing_ok=True)

# 清单输出
files = sorted(p.name for p in BASE.iterdir())
print("fixtures:", len(files))
for f in files:
    print(" ", f, (BASE / f).stat().st_size)
