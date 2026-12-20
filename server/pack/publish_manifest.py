#!/usr/bin/env python3
"""Generate 森域长物整合包 manifest.json (v2: 两预设+可选分类) from Modrinth API.

选型基于 Aer晨QwQ AC26.3 基础整合包。每个模组标 id/name/group/presetFull/
presetLite/note：core 定死，scenery/building/decor 完整版默认开、轻量版关，
extra 默认全关逐个勾。逐个核实 26.3 Fabric 正式版；无正式版跳过并报告，
仅 simple-voice-chat（与服务器 2.6.28 对应）与 mezzconfig（JEI 必需前置）
允许 beta 并在 note 标注。直链 Modrinth CDN，sha256 本地计算、sha512 与
Modrinth 公布值交叉核对。
"""
import argparse, hashlib, json, sys, urllib.parse, urllib.request
from datetime import datetime, timedelta, timezone
from pathlib import Path

GAME_VERSION, LOADER = "26.3", "fabric"
UA = {"User-Agent": "neol-pack-publisher/2.0 (NeoL modpack manifest)"}

# (stem, slug, 中文名, group, note, allow_beta)
MODS = [
    # 核心优化
    ("sodium","sodium","钠 Sodium","core","",False),
    ("lithium","lithium","锂 Lithium","core","",False),
    ("entityculling","entityculling","实体渲染优化","core","",False),
    ("ferritecore","ferrite-core","FerriteCore 内存优化","core","",False),
    ("krypton","krypton","Krypton 网络优化","core","",False),
    ("immediatelyfast","immediatelyfast","ImmediatelyFast 界面优化","core","",False),
    ("modernfix","modernfix-mvus","现代化修复 ModernFix","core","",False),
    ("cull-leaves","cull-leaves","树叶优化","core","",False),
    ("sodium-extra","sodium-extra","钠扩展","core","",False),
    ("reeses-sodium-options","reeses-sodium-options","Reese 钠界面","core","",False),
    # 核心功能
    ("xaeros-minimap","xaeros-minimap","Xaero 小地图","core","",False),
    ("xaeros-world-map","xaeros-world-map","Xaero 世界地图","core","",False),
    ("xaeroplus","xaeroplus","Xaero 玩家位置","core","",False),
    ("jei","jei","JEI 物品管理器","core","",False),
    ("jade","jade","玉 Jade","core","",False),
    ("appleskin","appleskin","苹果皮","core","",False),
    ("ok-zoomer","ok-zoomer","视角缩放","core","",False),
    ("lightweight-inventory-sorting","lightweight-inventory-sorting","轻量物品整理","core","",False),
    ("mouse-tweaks","mouse-tweaks","鼠标手势","core","",False),
    ("continuity","continuity","连接纹理","core","",False),
    ("gamma-utils","gamma-utils","伽玛工具","core","",False),
    ("skinrestorer","skinrestorer","皮肤恢复器","core","",False),
    ("chat-heads","chat-heads","聊天头像","core","",False),
    ("imblocker","imblocker-original","输入法修复","core","",False),
    ("no-resource-pack-warnings","no-resource-pack-warnings","禁用警告提示","core","",False),
    ("simple-voice-chat","simple-voice-chat","Simple Voice Chat 语音","core","与服务器 2.6.28 对应的 beta 版",True),
    # 前置
    ("fabric-api","fabric-api","Fabric API","core","",False),
    ("malilib","malilib","MaLiLib 前置","core","",False),
    ("cloth-config","cloth-config","Cloth Config 前置","core","",False),
    ("yacl","yacl","YACL 前置","core","",False),
    ("fabric-language-kotlin","fabric-language-kotlin","Kotlin 语言库","core","",False),
    ("collective","collective","Collective 前置","core","",False),
    ("creativecore","creativecore","CreativeCore 前置","core","",False),
    ("forge-config-api-port","forge-config-api-port","ForgeConfig 前置","core","",False),
    ("mezzconfig","mezzconfig","MezzConfig 前置","core","JEI 必需前置，仅 beta 版",True),
    # 装饰（完整版装，轻量版不装）
    ("chatanimation","chatanimation","聊天动画","decor","",False),
    ("3dskinlayers","3dskinlayers","3D 皮肤层","decor","",False),
    ("wavey-capes","wavey-capes","飘扬披风","decor","",False),
    ("detail-armor-bar","detail-armor-bar-reconstructed","细节盔甲条","decor","",False),
    ("eclipseui","eclipseui","EclipseUI 前置","decor","细节盔甲条必需前置",False),
    ("entity-model-features","entity-model-features","实体模型特性 EMF","decor","",False),
    ("entitytexturefeatures","entitytexturefeatures","实体纹理特性 ETF","decor","",False),
    ("smooth-scroll","smooth-scroll","平滑滚动","decor","",False),
    ("sodium-blur","sodium-blur","界面背景模糊","decor","",False),
    # 风景沉浸
    ("iris","iris","Iris 光影","scenery","装但默认不启用光影包",False),
    ("fism","fism","快速 Iris 阴影","scenery","",False),
    ("presence-footsteps","presence-footsteps","脚步声","scenery","",False),
    ("fallingleaves","fallingleaves","落叶","scenery","",False),
    ("lambdynamiclights","lambdynamiclights","动态光源","scenery","",False),
    # 建筑生电
    ("litematica","litematica","投影 Litematica","building","",False),
    ("litematica-printer","litematica-printer","投影打印机","building","注意服务器规则",False),
    ("tweakeroo","tweakeroo","Tweakeroo","building","",False),
    ("minihud","minihud","MiniHUD","building","",False),
    ("schematicpreview","schematicpreview","原理图预览","building","",False),
    # 额外增强（默认全关）
    ("distanthorizons","distanthorizons","地平线 Distant Horizons","extra","超远视距，吃内存与 CPU",False),
    ("ambientsounds","ambientsounds","自然音效 AmbientSounds","extra","体积大，环境音效",False),
    ("flashback","flashback","Flashback 录像","extra","体积很大，仅录视频需要",False),
]

def get_json(url):
    with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=60) as r:
        return json.load(r)

def latest_stable_loader():
    for v in get_json("https://meta.fabricmc.net/v2/versions/loader"):
        if v.get("stable"): return v["version"]
    raise RuntimeError("no stable Fabric Loader")

def pick_version(slug, allow_beta):
    qs = urllib.parse.urlencode({"game_versions": json.dumps([GAME_VERSION]), "loaders": json.dumps([LOADER])})
    versions = get_json(f"https://api.modrinth.com/v2/project/{slug}/version?{qs}")
    cands = [v for v in versions if GAME_VERSION in (v.get("game_versions") or []) and LOADER in (v.get("loaders") or [])
             and (v.get("version_type") == "release" or (allow_beta and v.get("version_type") == "beta"))]
    if not cands: return None
    # 正式版优先，其次日期最新
    cands.sort(key=lambda v: (v.get("version_type") == "release", v["date_published"]), reverse=True)
    return cands[0]

def primary_file(version):
    files = version.get("files") or []
    for f in files:
        if f.get("primary"): return f
    jars = [f for f in files if f["filename"].lower().endswith(".jar")]
    return jars[0] if jars else (files[0] if files else None)

def download_hashes(url):
    h256, h512, size = hashlib.sha256(), hashlib.sha512(), 0
    with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=300) as r:
        while True:
            chunk = r.read(1 << 20)
            if not chunk: break
            h256.update(chunk); h512.update(chunk); size += len(chunk)
    return h256.hexdigest(), h512.hexdigest(), size

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pack-version", default="2.0.0")
    ap.add_argument("--out", default=str(Path(__file__).with_name("manifest.json")))
    args = ap.parse_args()
    loader_version = latest_stable_loader()
    print(f"Fabric Loader latest stable: {loader_version}")
    files, excluded = [], []
    for stem, slug, name, group, note, allow_beta in MODS:
        version = pick_version(slug, allow_beta)
        if version is None:
            excluded.append((stem, slug)); print(f"EXCLUDE {slug}: no {GAME_VERSION} fabric release"); continue
        f = primary_file(version)
        if f is None:
            excluded.append((stem, slug)); print(f"EXCLUDE {slug}: no file"); continue
        sha256, sha512, size = download_hashes(f["url"])
        expected = (f.get("hashes") or {}).get("sha512")
        if expected and expected.lower() != sha512:
            print(f"ERROR {slug}: sha512 mismatch", file=sys.stderr); return 1
        print(f"OK {slug}: {version['version_number']} [{version['version_type']}] {size} bytes sha512 verified")
        files.append({
            "id": stem, "name": name, "group": group,
            "presetFull": group in ("core", "decor", "scenery", "building"),
            "presetLite": group == "core",
            "note": note,
            "path": f"mods/{stem}.jar", "url": f["url"],
            "sha256": sha256, "sha512": sha512, "size": size, "category": "mod",
            "modrinth": {"project": slug, "version": version["version_number"],
                         "versionId": version["id"], "filename": f["filename"]},
        })
    now = datetime.now(timezone(timedelta(hours=8)))
    manifest = {
        "packVersion": args.pack_version,
        "updatedAt": now.isoformat(timespec="seconds"),
        "changelog": "整合包 2.0：基于 Aer晨QwQ AC26.3 选型，完整版/轻量版两预设+可选分类（风景沉浸/建筑生电/额外增强），按电脑配置自动推荐，可自定义勾选。模组直链 Modrinth 官方 CDN。星光 ScalableLux 与更好的进度暂无 26.3 正式版，未收录。",
        "credit": "模组选型基于 Aer晨QwQ 的 AC26.3 基础整合包",
        "minecraft": GAME_VERSION,
        "loader": {"type": "fabric", "version": loader_version},
        "server": {"name": "森域长物", "address": "play.akihito.dpdns.org"},
        "files": files, "configs": [],
    }
    Path(args.out).write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    full = sum(f["size"] for f in files if f["presetFull"]); lite = sum(f["size"] for f in files if f["presetLite"])
    print(f"\nWrote {args.out}: {len(files)} files, {len(excluded)} excluded {excluded}")
    print(f"完整版 {full/1048576:.1f}MB / 轻量版 {lite/1048576:.1f}MB / 全部含额外 {sum(f['size'] for f in files)/1048576:.1f}MB")
    return 0

if __name__ == "__main__":
    sys.exit(main())
