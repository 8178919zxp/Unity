"""生成 S2 第三步 OBJ 只读检测的真实测试夹具，并记录生成后的 SHA-256。"""
from pathlib import Path
import hashlib
import json

BASE = Path(__file__).resolve().parent.parent / "obj-inspect"

FIXTURES = {
    "inspect_clean.obj": """# 干净完整模型：法线/UV/材质/对象分组齐全且均被使用
mtllib inspect_clean.mtl
o CleanObject
g CleanGroup
v 0 0 0
v 1 0 0
v 1 1 0
v 0 1 0
vt 0 0
vt 1 0
vt 1 1
vt 0 1
vn 0 0 1
usemtl clean_mat
f 1/1/1 2/2/1 3/3/1 4/4/1
""",
    "inspect_missing_attributes.obj": """# 模型整体缺少 vt 与 vn（OBJ 允许，应为 Warning 而不是 Error）
v 0 0 0
v 1 0 0
v 0 1 0
f 1 2 3
""",
    "inspect_degenerate_faces.obj": """# 退化面：重复顶点索引面 + 共线零面积面，另含一个正常面
v 0 0 0
v 1 0 0
v 2 0 0
v 0 1 0
vt 0 0
vt 1 0
vt 0 1
vn 0 0 1
f 1/1/1 2/2/1 2/2/1
f 1/1/1 2/2/1 3/3/1
f 1/1/1 2/2/1 4/3/1
""",
    "inspect_duplicate_vertex.obj": """# 重复顶点坐标：顶点 #4 与顶点 #1 坐标相同且分别被面引用
v 0 0 0
v 1 0 0
v 0 1 0
v 0 0 0
vt 0 0
vt 1 0
vn 0 0 1
f 1/1/1 2/2/1 3/1/1
f 4/1/1 2/2/1 3/1/1
""",
    "inspect_zero_normal.obj": """# 零长度法线（vn 为 0 0 0）
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vn 0 0 0
f 1/1/1 2/1/1 3/1/1
""",
    "inspect_extreme_coordinate.obj": """# 超大有限坐标（1e16，超过 1e15 阈值但仍是有限浮点数；三角形比例正常）
v 1e16 0 0
v 0 0 0
v 0 1e15 0
vt 0 0
vt 1 0
vn 0 0 1
f 1/1/1 2/2/1 3/1/1
""",
    "inspect_unused_data.obj": """# 未使用顶点/纹理坐标/法线/材质各一个
mtllib inspect_unused.mtl
v 0 0 0
v 1 0 0
v 0 1 0
v 9 9 9
vt 0 0
vt 1 0
vt 0 1
vt 0.5 0.5
vn 0 0 1
vn 0 1 0
usemtl unused_mat
usemtl used_mat
f 1/1/1 2/2/1 3/3/1
""",
    "inspect_material_no_mtllib.obj": """# 使用了 usemtl 但未声明 mtllib
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vn 0 0 1
usemtl mat_a
f 1/1/1 2/2/1 3/1/1
""",
    "inspect_material_face_mix.obj": """# 部分面在 usemtl 之前未指定材质，之后的面使用 mat_a
mtllib inspect_mix.mtl
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vn 0 0 1
f 1/1/1 2/2/1 3/1/1
usemtl mat_a
f 1/1/1 2/2/1 3/1/1
""",
    "inspect_mtllib_unused.obj": """# 声明了 mtllib 但未使用任何 usemtl 材质
mtllib unused_lib.mtl
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vn 0 0 1
f 1/1/1 2/2/1 3/1/1
""",
    "inspect_nodes.obj": """# 节点一致性：Root 通过子分组有面；Empty 无面；两个同级 Dup 重名
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vn 0 0 1
o Root
g Sub
f 1/1/1 2/2/1 3/1/1
o Empty
o Dup
f 1/1/1 2/2/1 3/1/1
o Dup
f 1/1/1 2/2/1 3/1/1
""",
    "inspect_face_without_node.obj": """# 前一个面未归属任何对象，之后声明对象并归属面
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vn 0 0 1
f 1/1/1 2/2/1 3/1/1
o Later
f 1/1/1 2/2/1 3/1/1
""",
    "inspect_no_faces.obj": """# 只有顶点/属性，没有任何面
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vn 0 0 1
""",
}


def main():
    BASE.mkdir(parents=True, exist_ok=True)
    hashes = {}
    for name, content in FIXTURES.items():
        path = BASE / name
        path.write_text(content, encoding="utf-8", newline="\n")
        hashes[name] = {
            "size": path.stat().st_size,
            "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
        }
        print(name, hashes[name]["size"], hashes[name]["sha256"][:16])
    (BASE / "hashes-before-s2-inspect.json").write_text(
        json.dumps(hashes, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    print("total fixtures:", len(hashes))


if __name__ == "__main__":
    main()
