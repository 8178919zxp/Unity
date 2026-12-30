"""生成第四阶段 S3 第二步 OBJ 修复规则测试夹具（真实 OBJ 文本文件，UTF-8 无 BOM，LF）。"""
import hashlib
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent / "repair"
ROOT.mkdir(parents=True, exist_ok=True)


def write(name, content):
    path = ROOT / name
    path.write_text(content, encoding="utf-8", newline="\n")


write("repair_unused_vertex.obj", """# 未使用顶点：开头(#0)、中间(#2)、末尾(#5)
o MeshA
v 9 9 9
v 0 0 0
v 8 8 8
v 1 0 0
v 0 1 0
v 7 7 7
vt 0 0
vt 1 0
vt 0 1
vn 0 0 1
usemtl mat_a
f 2/1/1 4/2/1 5/3/1
""")

write("repair_unused_texcoord.obj", """# 未使用 UV：开头(#0)、中间(#2)、末尾(#4)
mtllib repair_texcoord.mtl
o MeshB
v 0 0 0
v 1 0 0
v 0 1 0
vt 9 9
vt 0 0
vt 8 8
vt 1 0
vt 7 7
vt 0 1
vn 0 0 1
usemtl mat_a
f 1/2/1 2/4/1 3/6/1
""")

write("repair_unused_normal.obj", """# 未使用法线：开头(#0)、中间(#2)、末尾(#4)
o MeshC
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vt 0 1
vn 9 9 9
vn 0 0 1
vn 8 8 8
vn 0 1 0
vn 7 7 7
usemtl mat_a
f 1/1/2 2/2/4 3/3/2
""")

write("repair_all_three_polygons.obj", """# 三种未使用数据混合 + 三角形/四边形/五边形 + 混合面属性 + 多节点/多材质
mtllib repair_all.mtl
o RootA
g Group1
v 0 0 0
v 5 5 5
v 1 0 0
v 0 1 0
v 1 1 0
v 6 6 6
v 2 0 0
v 2 1 0
vt 9 9
vt 0 0
vt 1 0
vt 1 1
vt 0 1
vt 8 8
vn 0 0 1
vn 7 7 7
vn 0 1 0
usemtl mat_a
f 1/2/1 3/3/1 4/4/1
f 1/2/1 3/3/1 5/4/1 4/4/1
usemtl mat_b
f 1/2/1 3/3/2 7/3/2 8/3/2 4/4/2
f 1 3 4
f 1//1 3//1 4//1
f 1/2 3/3 4/4
""")

write("repair_negative_indices.obj", """# 负索引解析后仍有未使用数据（顶点/UV/法线末尾各 1 个）
o NegObj
v 0 0 0
v 1 0 0
v 0 1 0
v 9 9 9
vt 0 0
vt 1 0
vt 0 1
vt 8 8
vn 0 0 1
vn 7 7 7
usemtl mat_neg
f -4/-4/-2 -3/-3/-2 -2/-2/-2
""")

write("repair_all_texcoords_unused.obj", """# 声明了 UV 但所有面均未引用 UV（应删除全部 UV；重新检测会出现 missing_texcoords 提示）
o AllUVUnused
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vn 0 0 1
usemtl mat_a
f 1//1 2//1 3//1
""")

write("repair_all_normals_unused.obj", """# 声明了法线但所有面均未引用法线（应删除全部法线；重新检测会出现 missing_normals 提示）
o AllNormalUnused
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vt 1 0
vt 0 1
vn 0 0 1
vn 0 1 0
usemtl mat_a
f 1/1 2/2 3/3
""")

write("repair_mixed_missing_optional.obj", """# 混合缺失 UV/法线角点（-1）+ 未使用 UV/法线
o MixedOptional
v 0 0 0
v 1 0 0
v 0 1 0
v 1 1 0
vt 0 0
vt 1 0
vt 0 1
vt 1 1
vt 9 9
vn 0 0 1
vn 0 1 0
vn 8 8 8
usemtl mat_a
f 1/1/1 2/2 3/3/1
f 1/1 2/2 3/3 4/4
""")

write("repair_no_unused.obj", """# 所有顶点/UV/法线均被引用（无可修复数据）
o CleanObj
v 0 0 0
v 1 0 0
v 0 1 0
v 1 1 0
vt 0 0
vt 1 0
vt 1 1
vt 0 1
vn 0 0 1
usemtl mat_a
f 1/1/1 2/2/1 3/3/1 4/4/1
""")

write("repair_no_faces.obj", """# 只有顶点/UV/法线，没有任何面（无 unused_* 问题，规则不应删除任何数据）
o NoFaces
v 0 0 0
v 1 0 0
v 0 1 0
vt 0 0
vn 0 0 1
""")

write("repair_comment_only.obj", """# 只有注释，没有几何数据（解析为 1 个空网格；规则不删除数据）
""")

write("repair_materials_unused.obj", """# 含未使用材质 + 未使用顶点（规则不得改变材质顺序与面材质引用）
mtllib repair_materials.mtl
o MatObject
v 0 0 0
v 1 0 0
v 0 1 0
v 8 8 8
vt 0 0
vt 1 0
vt 0 1
vn 0 0 1
usemtl unused_mat
usemtl used_mat
f 1/1/1 2/2/1 3/3/1
""")

write("repair_material_reset.obj", """# 材质面之后出现空 usemtl（写入器会拒绝此类文档；规则本身仍应正确保留材质引用）
o ResetObj
v 0 0 0
v 1 0 0
v 0 1 0
v 8 8 8
usemtl mat_a
f 1 2 3
usemtl
f 1 2 3
""")

# 超过 100 个未使用顶点/UV/法线（用于验证规则精确数量不受检测报告 100 条上限影响）
lines = ["# 超过 100 个未使用顶点/UV/法线（各 105 个）", "o LargeUnused"]
lines += ["v 0 0 0", "v 1 0 0", "v 0 1 0"]
for i in range(105):
    lines.append(f"v {10 + i} 20 30")
lines += ["vt 0 0", "vt 1 0", "vt 0 1"]
for i in range(105):
    lines.append(f"vt 0.5 {0.5 + (i % 7) * 0.01:.2f}")
lines += ["vn 0 0 1"]
for i in range(105):
    lines.append(f"vn 1 {i} 0")
lines += ["usemtl mat_large", "f 1/1/1 2/2/1 3/3/1"]
write("repair_large_unused.obj", "\n".join(lines) + "\n")

hashes = {}
for path in sorted(ROOT.glob("*.obj")):
    hashes[path.name] = {
        "size": path.stat().st_size,
        "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
    }
(ROOT / "hashes-before-s3-step2.json").write_text(json.dumps(hashes, ensure_ascii=False, indent=2), encoding="utf-8")
print("fixtures:", len(hashes))
for name, meta in hashes.items():
    print(name, meta["size"], meta["sha256"][:12])
