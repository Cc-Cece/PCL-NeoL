#!/usr/bin/env python3
"""Generate 森域长物整合包 manifest.json (v2: 两预设+可选分类) from Modrinth API.

一级分区模组/光影包/资源包/配置预置。每个条目标 id/name/group/presetFull/
presetLite/note：core 定死，scenery/building/decor 完整版默认开、轻量版关，
extra 默认全关逐个勾。逐个核实 26.3 Fabric 正式版；无正式版跳过并报告，
仅 simple-voice-chat（与服务器 2.6.28 对应）与 mezzconfig（JEI 必需前置）
允许 beta 并在 note 标注。直链 Modrinth CDN，sha256 本地计算、sha512 与
Modrinth 公布值交叉核对。
"""
import argparse, hashlib, json, os, subprocess, sys, urllib.parse, urllib.request
from datetime import datetime, timedelta, timezone
from pathlib import Path

GAME_VERSION, LOADER = "26.3", "fabric"
# 三条下载路径：Modrinth 官方 CDN / MCIM 国内镜像（同路径换域名）/ 森域长物镜像（阿里云 8707 files/）
MCIM_HOST = "mod.mcimirror.top"
NEOL_MIRROR_BASE = "http://47.122.127.164:8707/files/"
ALIYUN_SSH = ["ssh", "-o", "UserKnownHostsFile=/home/hatch/.ssh/known_hosts",
              "-o", "StrictHostKeyChecking=yes", "-o", "IdentitiesOnly=yes",
              "-i", "/home/hatch/.ssh/id_ed25519", "admin@47.122.127.164"]

def make_urls(official_url, sha256, filename):
    """每文件三条路径：official / mcim（同路径换域名）/ neol（阿里云镜像，按 sha256 分目录不可变）。"""
    parsed = urllib.parse.urlparse(official_url)
    mcim = urllib.parse.urlunparse(parsed._replace(scheme="https", netloc=MCIM_HOST))
    neol = NEOL_MIRROR_BASE + sha256 + "/" + urllib.parse.quote(filename)
    return {"official": official_url, "mcim": mcim, "neol": neol}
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
    # 动态模糊 sodium-blur/MotionBlurPlus 已于清单 2.2.2 彻底移除（用户确认不要），勿加回。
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
    ("schematicpreview","schematicpreview","原理图预览","building","",False),
    # 额外增强（默认全关）
    ("distanthorizons","distanthorizons","地平线 Distant Horizons","extra","超远视距，吃内存与 CPU",False),
    ("ambientsounds","ambientsounds","自然音效 AmbientSounds","extra","体积大，环境音效",False),
    ("flashback","flashback","Flashback 录像","extra","体积很大，仅录视频需要",False),
    ("minihud","minihud","MiniHUD","extra","光照/坐标信息显示",False),
]

# 远程下发配置第一批：(相对路径, 策略, 版本, 依赖模组id)；内容在 config-presets/ 下同名文件，
# 内嵌进 manifest.json 随清单下发（小文件免单独托管）。策略 default 首次写入不覆盖 /
# force 每次覆盖（服务器统一项）/ merge 只合并指定键、版本升级重推。
CONFIGS = [
    ("options.txt", "merge", 3, ""),
    ("config/voicechat/voicechat-client.properties", "merge", 1, "simple-voice-chat"),
    ("config/xaero/minimap/profiles/default.cfg", "merge", 1, "xaeros-minimap"),
    ("config/xaero/world-map/profiles/default.cfg", "merge", 1, "xaeros-world-map"),
    ("config/minihud.json", "merge", 1, "minihud"),
    ("config/litematica.json", "merge", 1, "litematica"),
    ("config/iris.properties", "merge", 1, "iris"),
    ("config/sodium-options.json", "merge", 1, "sodium"),
    ("config/jade/jade.json", "default", 1, "jade"),
    ("config/lambdynlights.toml", "default", 1, "lambdynamiclights"),
    # 第二批（已装未预置；merge 只改指定键，default 首次写入）
    ("config/appleskin.json5", "default", 1, "appleskin"),
    ("config/entityculling.json", "merge", 1, "entityculling"),
    ("config/sodium-extra-options.json", "merge", 1, "sodium-extra"),
    ("config/jei/client/default/jei-client.ini", "merge", 1, "jei"),
    ("config/tweakeroo.json", "merge", 1, "tweakeroo"),
    ("config/continuity.json", "default", 1, "continuity"),
    ("config/gammautils.json", "merge", 1, "gamma-utils"),
    ("config/chat_heads.json5", "default", 1, "chat-heads"),
    ("config/chatanimation.json", "default", 1, "chatanimation"),
    ("config/detailarmorbar.json", "merge", 1, "detail-armor-bar"),
    ("config/fallingleaves2.json", "merge", 1, "fallingleaves"),
    ("config/presencefootsteps/userconfig.json5", "default", 1, "presence-footsteps"),
    # ChatImage 图床中转配置：merge 把中转地址/共用令牌等键合并进已有配置（覆盖同名键），
    # 版本升级才重推（令牌轮换时升版本）。内容含共用中转令牌，勿提交公开仓库。
    ("config/chatimage-imagehost.json", "merge", 1, "chatimage"),
    # ChatImage 图片显示尺寸：merge 只覆盖 limitWidth/limitHeight 两键，统一预览大小。
    ("config/chatimageconfig.json", "merge", 1, "chatimage"),
]

# 本地模组（无 Modrinth 直链，jar 存 local-mods/，只走森域长物镜像分发）
# (stem, 中文名, group, note, local-mods 下文件名, 版本)
LOCAL_MODS = [
    ("chatimage", "聊天图片 ChatImage", "core", "QQ 图片悬浮预览，粘贴/选图发图", "ChatImage-1.4.7-port.7+26.3.jar", "1.4.7-port.7+26.3"),
]

# 本地资源包（自制，源文件在 zh-pack/，打包 zip 只走森域长物镜像分发）
# group=core 定死不可关，完整版轻量版都装；category=resourcepack 由启动器首次同步默认启用。
# (stem, 中文名, note, 源目录, zip 文件名, 版本)
LOCAL_RESOURCEPACKS = [
    ("neol-zh", "森域长物汉化包", "Sodium/Xaero 地图/JEI 等模组简体中文补译", "zh-pack", "NeoL-ZhPack.zip", "1.1.0"),
]

def build_local_resourcepack_entries():
    """把 LOCAL_RESOURCEPACKS 源目录确定性打包为 zip（写 local-resourcepacks/），生成清单条目。"""
    import io, zipfile
    entries = []
    for stem, name, note, src_dir, filename, version in LOCAL_RESOURCEPACKS:
        base = Path(__file__).with_name(src_dir)
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED) as z:
            for p in sorted(base.rglob("*")):
                if p.is_file():
                    info = zipfile.ZipInfo(p.relative_to(base).as_posix(), date_time=(2026, 1, 1, 0, 0, 0))
                    info.compress_type = zipfile.ZIP_DEFLATED
                    info.external_attr = 0o644 << 16
                    z.writestr(info, p.read_bytes())
        data = buf.getvalue()
        out = Path(__file__).with_name("local-resourcepacks") / filename
        out.parent.mkdir(exist_ok=True)
        out.write_bytes(data)
        sha256 = hashlib.sha256(data).hexdigest()
        sha512 = hashlib.sha512(data).hexdigest()
        neol = NEOL_MIRROR_BASE + sha256 + "/" + urllib.parse.quote(filename)
        print(f"OK local resourcepack {stem}: {version} {len(data)} bytes sha256={sha256}")
        entries.append({
            "id": stem, "name": name, "group": "core",
            "presetFull": True, "presetLite": True,
            "note": note,
            "path": f"resourcepacks/{filename}", "url": neol,
            "urls": {"official": neol, "mcim": neol, "neol": neol},
            "sha256": sha256, "sha512": sha512, "size": len(data), "category": "resourcepack",
            "modrinth": {"project": "", "version": version, "versionId": "", "filename": filename},
        })
    return entries

# 光影包（完整版装、轻量版不装；默认启用按显卡分档由启动器首次同步写入）
# (id, slug, 中文名, group, note)
SHADERS = [
    ("complementary-reimagined","complementary-reimagined","Complementary Reimagined","shader-low","原版风，核显可跑，低配默认"),
    ("bsl","bsl-shaders","BSL","shader-mid","经典写实，中/高配默认"),
    ("bliss","bliss-shader","Bliss","shader-mid","氛围感"),
    ("solas","solas-shader","Solas","shader-mid","奇幻风"),
    ("photon","photon-shader","Photon","shader-high","高配画面上限"),
]

# 资源包（完整版装并默认启用、轻量版不装）
RESOURCEPACKS = [
    ("fresh-animations","fresh-animations","Fresh Animations 生物动画","rp-anim","生物动作更生动"),
    ("fresh-animations-extensions","fresh-animations-extensions","Fresh Animations 扩展","rp-anim","更多生物动画"),
    ("fresh-animations-classic-horses","fresh-animations-classic-horses","经典马匹动画","rp-anim","马匹动画扩展"),
    ("stay-true","stay-true-x-better-ores-3d","Stay True 材质","rp-tex","原版风细节材质（Stay True 本体无 Modrinth 直链，用含 Stay True 的 3D 矿石合集替代）"),
    ("animated-ore","animated-ore","Animated Ore 发光矿石","rp-tex","矿石发光易辨认"),
    ("xaero-map-frame","xaeros-map-frame","Xaero 小地图边框","rp-ui","小地图边框美化"),
]

def build_configs():
    base = Path(__file__).with_name("config-presets")
    out = []
    for rel, policy, version, requires in CONFIGS:
        content = (base / rel).read_text(encoding="utf-8")
        entry = {
            "path": rel, "policy": policy, "version": version,
            "requiresId": requires, "content": content,
            "sha256": hashlib.sha256(content.encode("utf-8")).hexdigest(),
        }
        # options.txt 全新安装需完整模板打底（片段会被游戏首次加载重置），模板随清单内嵌
        template = base / (Path(rel).stem + "-template" + Path(rel).suffix)
        if template.exists():
            entry["templateContent"] = template.read_text(encoding="utf-8")
        out.append(entry)
    return out

def get_json(url):
    with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=60) as r:
        return json.load(r)

def latest_stable_loader():
    for v in get_json("https://meta.fabricmc.net/v2/versions/loader"):
        if v.get("stable"): return v["version"]
    raise RuntimeError("no stable Fabric Loader")

def pick_version(slug, allow_beta, loaders=None):
    loaders = loaders or [LOADER]
    qs = urllib.parse.urlencode({"game_versions": json.dumps([GAME_VERSION]), "loaders": json.dumps(loaders)})
    versions = get_json(f"https://api.modrinth.com/v2/project/{slug}/version?{qs}")
    cands = [v for v in versions if GAME_VERSION in (v.get("game_versions") or []) and any(l in (v.get("loaders") or []) for l in loaders)
             and (v.get("version_type") == "release" or (allow_beta and v.get("version_type") == "beta"))]
    if not cands: return None
    # 正式版优先，其次日期最新
    cands.sort(key=lambda v: (v.get("version_type") == "release", v["date_published"]), reverse=True)
    return cands[0]

def pick_version_any(slug, loaders):
    """资源包版本标注常滞后于游戏版本：取最新正式版（pack_format 兼容性由游戏判定）。"""
    versions = get_json(f"https://api.modrinth.com/v2/project/{slug}/version")
    cands = [v for v in versions if any(l in (v.get("loaders") or []) for l in loaders)
             and v.get("version_type") == "release"]
    if not cands: return None
    cands.sort(key=lambda v: v["date_published"], reverse=True)
    return cands[0]

def primary_file(version):
    files = version.get("files") or []
    for f in files:
        if f.get("primary"): return f
    jars = [f for f in files if f["filename"].lower().endswith((".jar", ".zip"))]
    return jars[0] if jars else (files[0] if files else None)

def download_hashes(url):
    h256, h512, size = hashlib.sha256(), hashlib.sha512(), 0
    with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=300) as r:
        while True:
            chunk = r.read(1 << 20)
            if not chunk: break
            h256.update(chunk); h512.update(chunk); size += len(chunk)
    return h256.hexdigest(), h512.hexdigest(), size


REMOTE_MIRROR_SCRIPT = r"""
import hashlib, json, os, shutil, sys, urllib.request
manifest = json.load(sys.stdin)
base = "/home/admin/neol-pack/files"
os.makedirs(base, exist_ok=True)
keep = set()
ok = skip = fail = 0
for f in manifest["files"]:
    sha = f["sha256"]
    filename = f["path"].rsplit("/", 1)[-1]
    keep.add(sha)
    dest_dir = os.path.join(base, sha)
    dest = os.path.join(dest_dir, filename)
    if os.path.isfile(dest):
        h = hashlib.sha256(open(dest, "rb").read()).hexdigest()
        if h == sha:
            skip += 1
            continue
    os.makedirs(dest_dir, exist_ok=True)
    tmp = dest + ".tmp"
    done = False
    for url in (f["urls"]["official"], f["urls"]["mcim"]):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "neol-pack-mirror/1.0"})
            h = hashlib.sha256()
            with urllib.request.urlopen(req, timeout=300) as r, open(tmp, "wb") as out:
                while True:
                    chunk = r.read(1 << 20)
                    if not chunk:
                        break
                    h.update(chunk)
                    out.write(chunk)
            if h.hexdigest() == sha:
                os.replace(tmp, dest)
                done = True
                break
            print("HASH MISMATCH", filename, url, flush=True)
        except Exception as e:
            print("FAIL", filename, url, e, flush=True)
    if done:
        ok += 1
        print("OK", filename, f["size"], flush=True)
    else:
        fail += 1
        if os.path.exists(tmp):
            os.remove(tmp)
# 清理清单已不引用的旧镜像目录
pruned = 0
for name in os.listdir(base):
    if name not in keep:
        shutil.rmtree(os.path.join(base, name), ignore_errors=True)
        pruned += 1
print(f"MIRROR DONE ok={ok} skip={skip} fail={fail} pruned={pruned}")
sys.exit(1 if fail else 0)
"""

def push_mirror(manifest):
    """阿里云服务器本地把全部文件下载一份到 neol-pack/files/<sha256>/，校验后供 neol 路径下载。"""
    env = {k: v for k, v in os.environ.items()
           if k.lower() not in ("http_proxy", "https_proxy", "all_proxy")}
    import base64
    payload = json.dumps({"files": manifest["files"]})
    script_b64 = base64.b64encode(REMOTE_MIRROR_SCRIPT.encode()).decode()
    remote_cmd = (f"echo {script_b64} | base64 -d > /tmp/neol_mirror_sync.py"
                  " && python3 /tmp/neol_mirror_sync.py")
    proc = subprocess.run(ALIYUN_SSH + [remote_cmd], input=payload, text=True, env=env)
    return proc.returncode


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pack-version", default="2.2.2")
    ap.add_argument("--out", default=str(Path(__file__).with_name("manifest.json")))
    ap.add_argument("--reuse-mods", action="store_true",
                    help="复用现有 manifest 的模组条目，只重新拉光影/资源包与配置")
    ap.add_argument("--configs-only", action="store_true",
                    help="只把 config-presets 嵌入现有 manifest 并升版本，不重新拉模组")
    ap.add_argument("--local-resourcepacks-only", action="store_true",
                    help="只把本地资源包（汉化包）打包并更新现有 manifest 条目+升版本，不重新拉模组")
    ap.add_argument("--add-urls", action="store_true",
                    help="只给现有 manifest 每文件补三条下载路径（official/mcim/neol），不重新拉模组、不升版本")
    ap.add_argument("--push-mirror", action="store_true",
                    help="把清单全部文件同步一份到阿里云 neol-pack/files/ 镜像（服务器本地下载+sha256 校验+清理过期）")
    args = ap.parse_args()
    if args.add_urls:
        manifest = json.loads(Path(args.out).read_text(encoding="utf-8"))
        for f in manifest["files"]:
            filename = f["path"].rsplit("/", 1)[-1]
            f["urls"] = make_urls(f["url"], f["sha256"], filename)
        manifest["updatedAt"] = datetime.now(timezone(timedelta(hours=8))).isoformat(timespec="seconds")
        Path(args.out).write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(f"Wrote {args.out}: {len(manifest['files'])} files with official/mcim/neol urls, packVersion={manifest['packVersion']} unchanged")
        if args.push_mirror:
            return push_mirror(manifest)
        return 0
    if args.configs_only:
        manifest = json.loads(Path(args.out).read_text(encoding="utf-8"))
        manifest["packVersion"] = args.pack_version
        manifest["updatedAt"] = datetime.now(timezone(timedelta(hours=8))).isoformat(timespec="seconds")
        manifest["changelog"] = "整合包 " + args.pack_version + "：远程配置更新（首次写入不覆盖玩家改动，合并项版本升级才重推）。"
        manifest["configs"] = build_configs()
        Path(args.out).write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(f"Wrote {args.out}: packVersion={args.pack_version}, {len(manifest['configs'])} configs embedded, {len(manifest['files'])} files unchanged")
        return 0
    if args.local_resourcepacks_only:
        manifest = json.loads(Path(args.out).read_text(encoding="utf-8"))
        entries = build_local_resourcepack_entries()
        ids = {e["id"] for e in entries}
        manifest["files"] = [f for f in manifest["files"] if f.get("id") not in ids] + entries
        manifest["packVersion"] = args.pack_version
        manifest["updatedAt"] = datetime.now(timezone(timedelta(hours=8))).isoformat(timespec="seconds")
        manifest["changelog"] = ("整合包 " + args.pack_version + "：汉化包第二批补译（JEI、Xaero 小地图、OK Zoomer、"
                                 "平滑滚动、脚步声、Flashback 缺译词条补齐简体中文，完整版与轻量版均含）；"
                                 "本次为强制更新，同步后才能启动游戏。已启用汉化包的玩家同步后自动生效；"
                                 "未启用的已装玩家需在游戏资源包设置里手动启用一次汉化包。")
        manifest["configs"] = build_configs()
        Path(args.out).write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(f"Wrote {args.out}: packVersion={args.pack_version}, {len(manifest['files'])} files, {len(manifest['configs'])} configs")
        return 0
    loader_version = latest_stable_loader()
    print(f"Fabric Loader latest stable: {loader_version}")
    files, excluded = [], []
    if args.reuse_mods:
        old = json.loads(Path(args.out).read_text(encoding="utf-8"))
        files = [f for f in old["files"] if f.get("category", "mod") == "mod"]
        print(f"复用现有模组条目 {len(files)} 个")
    for stem, slug, name, group, note, allow_beta in ([] if args.reuse_mods else MODS):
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
            "urls": make_urls(f["url"], sha256, f"{stem}.jar"),
            "sha256": sha256, "sha512": sha512, "size": size, "category": "mod",
            "modrinth": {"project": slug, "version": version["version_number"],
                         "versionId": version["id"], "filename": f["filename"]},
        })
    for entries, category, loaders, folder in (
            (SHADERS, "shader", ["iris"], "shaderpacks"),
            (RESOURCEPACKS, "resourcepack", ["minecraft"], "resourcepacks")):
        for stem, slug, name, group, note in entries:
            version = pick_version(slug, False, loaders)
            if version is None and category == "resourcepack":
                version = pick_version_any(slug, loaders)
                if version is not None:
                    print(f"NOTE {slug}: 无 {GAME_VERSION} 标注，取最新正式版 {version['version_number']}（标注至 {max(version.get('game_versions') or ['?'])}）")
            if version is None:
                excluded.append((stem, slug)); print(f"EXCLUDE {slug}: no {GAME_VERSION} {loaders} release"); continue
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
                "presetFull": True, "presetLite": False,
                "note": note,
                "path": f"{folder}/{f['filename']}", "url": f["url"],
                "urls": make_urls(f["url"], sha256, f["filename"]),
                "sha256": sha256, "sha512": sha512, "size": size, "category": category,
                "modrinth": {"project": slug, "version": version["version_number"],
                             "versionId": version["id"], "filename": f["filename"]},
            })
    # 本地模组：jar 在 local-mods/，三条路径都指向森域长物镜像（发布前先把 jar 传到镜像对应 sha256 目录）
    for stem, name, group, note, filename, version in LOCAL_MODS:
        if any(f["id"] == stem for f in files):
            continue
        data = (Path(__file__).with_name("local-mods") / filename).read_bytes()
        sha256 = hashlib.sha256(data).hexdigest()
        sha512 = hashlib.sha512(data).hexdigest()
        neol = NEOL_MIRROR_BASE + sha256 + "/" + urllib.parse.quote(f"{stem}.jar")
        print(f"OK local {stem}: {version} {len(data)} bytes sha256={sha256}")
        files.append({
            "id": stem, "name": name, "group": group,
            "presetFull": group in ("core", "decor", "scenery", "building"),
            "presetLite": group == "core",
            "note": note,
            "path": f"mods/{stem}.jar", "url": neol,
            "urls": {"official": neol, "mcim": neol, "neol": neol},
            "sha256": sha256, "sha512": sha512, "size": len(data), "category": "mod",
            "modrinth": {"project": "", "version": version, "versionId": "", "filename": filename},
        })
    files += [e for e in build_local_resourcepack_entries()
              if not any(f["id"] == e["id"] for f in files)]
    now = datetime.now(timezone(timedelta(hours=8)))
    manifest = {
        "packVersion": args.pack_version,
        "updatedAt": now.isoformat(timespec="seconds"),
        "changelog": "整合包 " + args.pack_version + "：新增聊天图片 ChatImage（完整版与轻量版均含），QQ 群图片悬浮预览、粘贴/选图发图；本次为强制更新，同步后才能启动游戏。",
        "minecraft": GAME_VERSION,
        "loader": {"type": "fabric", "version": loader_version},
        "server": {"name": "森域长物", "address": "play.akihito.dpdns.org"},
        "files": files, "configs": build_configs(),
    }
    Path(args.out).write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    full = sum(f["size"] for f in files if f["presetFull"]); lite = sum(f["size"] for f in files if f["presetLite"])
    print(f"\nWrote {args.out}: {len(files)} files, {len(excluded)} excluded {excluded}")
    print(f"完整版 {full/1048576:.1f}MB / 轻量版 {lite/1048576:.1f}MB / 全部含额外 {sum(f['size'] for f in files)/1048576:.1f}MB")
    if args.push_mirror:
        return push_mirror(manifest)
    return 0

if __name__ == "__main__":
    sys.exit(main())
