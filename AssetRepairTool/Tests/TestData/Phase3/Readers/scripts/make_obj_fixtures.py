"""生成第四阶段 S2 第一步（OBJ 只读解析原型）的真实 OBJ 测试夹具。
所有文件仅写入归档目录下的 obj，不触碰其他夹具。
"""
from pathlib import Path
import hashlib
import json

BASE = Path(__file__).resolve().parent.parent / "obj"
BASE.mkdir(parents=True, exist_ok=True)

files = {}

files["obj_basic.obj"] = """# 基础 OBJ 测试样例（UTF-8 注释，含空行）

mtllib materials.mtl extra_library.mtl
o Cube
g Front
v 0 0 0
v 1 0 0
v 1 1 0
v 0 1 0
vt 0 0
vt 1 0
vt 1 1
vt 0 1
vn 0 0 1
usemtl mat_front
f 1/1/1 2/2/1 3/3/1 4/4/1
g Side
usemtl mat_side
f 1//1 2//1 3//1
f 1 2 3
o SecondObject
usemtl mat_front
f 1/1/1 2/2/1 4/4/1
"""

files["obj_negative_indices.obj"] = """# 负索引样例
o Negative
v 0 0 0
v 1 0 0
v 1 1 0
v 0 1 0
vt 0 0
vt 1 0
vt 1 1
vt 0 1
vn 0 0 1
f -4/-4/-1 -3/-3/-1 -2/-2/-1 -1/-1/-1
f -4//-1 -2//-1 -1//-1
"""

files["obj_polygon.obj"] = """# 多边形样例（五边形/六边形，不应在解析阶段三角化）
v 0 0 0
v 1 0 0
v 1.2 0.8 0
v 0.5 1.5 0
v -0.2 0.7 0
v 0 0 0
vt 0 0
vt 1 0
vt 1 1
vt 0 1
vt -1 1
vt -1 0
vn 0 0 1
f 1 2 3 4 5
f 1/1/1 2/2/1 3/3/1 4/4/1 5/5/1 6/6/1
"""

files["obj_missing_attributes.obj"] = """# 缺失属性与混合角点形式样例
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vn 0 0 1
f 1 2 3
f 1/1 2/2 3/1
f 1//1 2//1 3//1
f 1/1 2//1 3/1
"""

files["obj_invalid_index_out_of_range.obj"] = """v 0 0 0
v 1 0 0
v 0 1 0
f 1 2 4
"""

files["obj_invalid_index_zero.obj"] = """v 0 0 0
v 1 0 0
v 0 1 0
f 0 1 2
"""

files["obj_invalid_negative_index.obj"] = """v 0 0 0
v 1 0 0
f -3 -1 -2
"""

files["obj_invalid_missing_uv_target.obj"] = """v 0 0 0
v 1 0 0
v 0 1 0
f 1/1 2/1 3/1
"""

files["obj_empty.obj"] = ""

files["obj_truncated_face.obj"] = """v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vt 0 1
vn 0 0 1
f 1/1/1 2/2/1 3/3/
"""

files["obj_invalid_missing_component.obj"] = """v 0 0
"""

files["obj_invalid_face_too_few.obj"] = """v 0 0 0
v 1 0 0
f 1 2
"""

files["obj_invalid_nan.obj"] = """v NaN 0 0
"""

files["obj_invalid_infinity.obj"] = """v 1e999 0 0
"""

files["obj_invalid_number_format.obj"] = """v 1.0 abc 0
"""

files["obj_unknown_directives.obj"] = """# 未知指令样例
v 0 0 0
v 1 0 0
v 0 1 0
s 1
s off
vp 0 0 0
l 1 2
custom_directive foo bar
f 1 2 3
"""

files["obj_unsupported_extras.obj"] = """# 额外分量（w / 顶点颜色 / 多余分量）样例
v 0 0 0 1
v 1 0 0 0.5 0.5 0.5
v 0 1 0
vt 0.5
vt 0.5 0.5 0
vt 0 1
vn 0 0 1 0
f 1/1/1 2/2/1 3/3/1
"""

files["obj_中文路径.obj"] = """# 中文 UTF-8 样例
o 中文对象
g 中文分组
v 0 0 0
v 1 0 0
v 0 1 0
usemtl 中文材质
f 1 2 3
"""

for name, content in files.items():
    path = BASE / name
    path.write_text(content, encoding="utf-8", newline="\n")
    print(f"{name}: {path.stat().st_size} bytes")

snap = {}
for p in sorted(BASE.glob("*.obj")):
    snap[p.name] = {"size": p.stat().st_size, "sha256": hashlib.sha256(p.read_bytes()).hexdigest()}
(BASE / "hashes-before-s2.json").write_text(json.dumps(snap, ensure_ascii=False, indent=2), encoding="utf-8")
print("total fixtures:", len(snap))
