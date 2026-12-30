import hashlib
import json
from pathlib import Path

BASE = Path(__file__).resolve().parent.parent / "fidelity"
BASE.mkdir(parents=True, exist_ok=True)

COMMON = (
    "v 0 0 0\n"
    "v 1 0 0\n"
    "v 0 1 0\n"
    "v 9 9 9\n"
    "vt 0 0\n"
    "vt 1 0\n"
    "vt 0 1\n"
    "vn 0 0 1\n"
    "f 1/1/1 2/2/1 3/3/1\n"
)

def write(name, text):
    p = BASE / name
    p.write_text(text, encoding="utf-8", newline="\n")

# 允许：单位 w（齐次等价，安全规范化）
write("fid_w_unit.obj",
      "# 单位 w 分量（w=1 等价 x y z）\nv 0 0 0 1\nv 1 0 0 1\nv 0 1 0 1\nv 9 9 9 1\n"
      "vt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nf 1/1/1 2/2/1 3/3/1\n")

# 阻断：非单位 w
write("fid_w_nonunit.obj", "# 非单位 w 分量\n" + "v 0 0 0 2\nv 1 0 0\nv 0 1 0\nv 9 9 9\n"
      "vt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nf 1/1/1 2/2/1 3/3/1\n")

# 阻断：顶点颜色（6 分量 x y z r g b）
write("fid_vertex_color.obj", "# 顶点颜色\nv 0 0 0 1 0 0\nv 1 0 0 0 1 0\nv 0 1 0 0 0 1\nv 9 9 9 1 1 1\n"
      "vt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nf 1/1/1 2/2/1 3/3/1\n")

# 阻断：vt 额外分量
write("fid_vt_extra.obj", "# vt 多余分量\nv 0 0 0\nv 1 0 0\nv 0 1 0\nv 9 9 9\n"
      "vt 0 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1\nf 1/1/1 2/2/1 3/3/1\n")

# 阻断：vn 额外分量
write("fid_vn_extra.obj", "# vn 多余分量\nv 0 0 0\nv 1 0 0\nv 0 1 0\nv 9 9 9\n"
      "vt 0 0\nvt 1 0\nvt 0 1\nvn 0 0 1 0\nf 1/1/1 2/2/1 3/3/1\n")

# 允许：单分量 vt（v 缺省 0，安全规范化）
write("fid_vt_single.obj", "# 单分量 vt\nv 0 0 0\nv 1 0 0\nv 0 1 0\nv 9 9 9\n"
      "vt 0.5\nvt 1\nvt 0\nvn 0 0 1\nf 1/1/1 2/2/1 3/3/1\n")

# 允许：s off
write("fid_s_off.obj", "s off\n" + COMMON)
# 允许：s 0
write("fid_s_zero.obj", "s 0\n" + COMMON)
# 阻断：s 1
write("fid_s_one.obj", "s 1\n" + COMMON)
# 阻断：l 线元素
write("fid_line.obj", "v 0 0 0\nv 1 0 0\nv 0 1 0\nv 9 9 9\nl 1 2\nf 1 2 3\n")
# 阻断：p 点元素
write("fid_point.obj", "v 0 0 0\nv 1 0 0\nv 0 1 0\nv 9 9 9\np 1\nf 1 2 3\n")
# 阻断：未知指令
write("fid_unknown.obj", "v 0 0 0\nv 1 0 0\nv 0 1 0\nv 9 9 9\ncustom_thing 1 2\nf 1 2 3\n")

# 阻断：一行多个 g 名称
write("fid_multi_group.obj", "o Root\ng GroupA GroupB\n" + COMMON)

# 阻断：根级 g（无前置 o）
write("fid_root_group.obj", "g Grid\n" + COMMON)

# 允许：根级 g 以外的安全规范化综合（注释/空行/负索引/单位 w/单分量 vt/s off）
write("fid_safe_normalize.obj",
      "# 安全规范化综合样例\n\no Safe\n"
      "v 0 0 0 1\nv 1 0 0 1\nv 0 1 0 1\nv 9 9 9 1\n"
      "vt 0.5\nvt 1 0\nvt 0 1\nvn 0 0 1\n"
      "s off\n"
      "f -4/-3/1 -3/-2/1 -2/-1/1\n")

# 允许：空 g 指令（重置为当前对象节点，语义等价）
write("fid_empty_group.obj", "o Root\n" + COMMON.replace("f 1/1/1 2/2/1 3/3/1\n", "g\nf 1/1/1 2/2/1 3/3/1\n"))

files = sorted(p for p in BASE.glob("*.obj"))
hashes = {}
for p in files:
    hashes[p.name] = hashlib.sha256(p.read_bytes()).hexdigest()
out = BASE / "hashes-before-s3-batch2.json"
out.write_text(json.dumps(hashes, ensure_ascii=False, indent=2), encoding="utf-8")
print("generated", len(files), "fixtures ->", BASE)
print("hashes", len(hashes))
