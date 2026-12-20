# 森域长物远端文件发布说明

阿里云 `47.122.127.164` 上 `neol-pack` 服务（systemd，admin 用户 python http.server）
把 `/home/admin/neol-pack/` 以 8707 端口对外提供静态文件。启动器直连拉取（不走代理）。

## 文件

| 远端路径 | URL | 说明 |
|---|---|---|
| `/home/admin/neol-pack/manifest.json` | `http://47.122.127.164:8707/manifest.json` | 优化整合包清单，由 `publish_manifest.py` 生成 |
| `/home/admin/neol-pack/config.json` | `http://47.122.127.164:8707/config.json` | 远端配置：公告 / 服务器地址 / 主页卡片双顺序 / 清单地址 / 启动器版本，模板见本目录 `config.json` |
| `/home/admin/neol-pack/launcher/PCL-NeoL.exe` | `http://47.122.127.164:8707/launcher/PCL-NeoL.exe` | 启动器自更新下载的新版 exe |

## 更新整合包清单

```bash
python3 publish_manifest.py --pack-version <新版本> --out manifest.json
scp manifest.json admin@47.122.127.164:/home/admin/neol-pack/manifest.json
```

manifest 结构不要改（启动器 `NeoLCore.PackSync` 按现有字段解析）。

## 远程下发配置（configs）

预置文件在 `config-presets/`（路径与实例内相对路径一致），元数据在
`publish_manifest.py` 的 `CONFIGS` 表：策略 `default` 首次写入不覆盖 /
`force` 每次覆盖（服务器统一项）/ `merge` 只合并指定键保留其余、版本升级重推；
`requiresId` 为依赖模组，未选中安装时跳过。内容内嵌进 manifest 随清单下发。
只更新配置不拉模组：`python3 publish_manifest.py --configs-only --pack-version <新版本>`。
本地已应用版本记在实例 `.neol-pack.json` 的 `configVersions`。

## 更新远端配置

改本目录 `config.json` 后覆盖远端同名文件即可，启动器下次启动（或点检查更新）生效；
拉取失败时启动器读本地缓存 `neol-config-cache.json`，再失败用内置默认值。

字段说明：

- `announcement`：主页公告卡，`date` / `title` / `text`。
- `server`：服务器名 / 地址 / 端口（地址卡、直达进服、servers.dat 预置共用）。
- `cardsNew` / `cardsVeteran`：主页卡片顺序，取值 `download` / `server` / `voice` / `announcement`。
- `pack.manifestUrl`：整合包清单地址；`pack.forceUpdate=true` 时开始游戏前只给更新选项。
- `launcher.latestVersion`：与启动器内 `ModBase.NeoLBuildVersion` 点分数字比较，大于本地即提示更新。
- `launcher.downloadUrl` / `launcher.sha256`：新版 exe 地址与其 SHA-256（小写十六进制）；
  sha256 为空时启动器跳过校验只记日志，正式发布务必填上。
- `launcher.forceUpdate=true`：启动检查到新版时弹窗只给更新选项。
- `launcher.changelog`：更新弹窗里展示的更新说明，可空。

## 发布新版启动器

1. 编译新版 exe，算 sha256。
2. 上传 exe 到 `/home/admin/neol-pack/launcher/PCL-NeoL.exe`（覆盖前先备份旧版）。
3. 更新 `config.json` 的 `launcher.latestVersion` / `launcher.sha256` / `launcher.changelog` 并覆盖远端。
4. 外部验证：`curl http://47.122.127.164:8707/config.json` 返回 200 且 JSON 可解析，
   `manifest.json` 仍 200。
