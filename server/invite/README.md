# 邀请码验证服务（PCL 森域长物修改版）

轻量验码服务，Python 标准库实现，无第三方依赖。对应方案
`launcher-plan.md` §4.2 与调研 `mumble-research.md` §3 路径 A：
启动器首次填邀请码 → 本服务校验 → 返回绑定游戏名与 Mumble 连接参数 →
启动器以该游戏名连接 Murmur 并注册证书，之后自动连接。

## 接口

公网入口（Caddy HTTPS 反代，本服务只绑回环 127.0.0.1:18085）：

- `GET https://relay.insar.top/invite/health`
  → `{"ok": true, "service": "neol-invite", "version": 1}`
- `POST https://relay.insar.top/invite/verify`，body `{"code": "K7QX3M"}`
  - 成功 200：`{"ok": true, "name": "<游戏名>", "admin": false,
    "mumble": {"host": "47.122.127.164", "port": 8706}}`
  - 失败 401：`{"ok": false, "error": "invalid_code"}`（错码/格式错/已作废
    统一返回，不泄露码是否存在）
  - 限速 429：`{"ok": false, "error": "rate_limited", "retry_after": 秒}`

码输入不区分大小写，可带连字符/空格（服务端归一化）。

## 安全设计

- 码：6 位，字母表 31 字符（A–Z 去 I/L/O + 数字 2–9，去 0/1），
  约 31^6 ≈ 8.9 亿组合；一人一码、与游戏名绑定。
- 服务器只存 `sha256(salt:code)`（每码独立 16 字节盐），
  `codes.json` 权限 600、属主服务账号；明文只存在管理员本地文件。
- 验码遍历全部条目并用 `hmac.compare_digest` 比较，时序不泄露命中项。
- 限速：同 IP 30 次/分钟；失败 5 次锁定 15 分钟（内存态，重启清零）。
  经 Caddy 时以 `X-Forwarded-For` 为客户端 IP（仅信任回环对端）。
- 日志只记 IP、结果、成功时的游戏名，绝不记码本身。
- 必须走 HTTPS：明文 HTTP 会让码在传输中裸奔，故只绑回环 + Caddy 反代，
  不单独开公网端口。

## 部署（阿里云）

- 代码：`/opt/neol-invite/invite_service.py`，码表 `/opt/neol-invite/codes.json`
- systemd：`neol-invite.service`（专用系统账号 `neol-invite`，开机自启）
- Caddy：`relay.insar.top` 下 `handle /invite/* { reverse_proxy 127.0.0.1:18085 }`

## 日常操作

- 生成新一批码：`gen_codes.py`（见其 docstring）。注意它会整表覆盖，
  追加单个码请手工按同样格式往 `codes.json` 加条目。
- 预留码改名发放：编辑服务器 `codes.json` 对应条目的 `name` 为对方游戏名
  （哈希不变），`sudo systemctl restart neol-invite`，再把明文码给对方。
- 作废单码：该条目 `"enabled": false` 后重启；不影响他人。
  注意：若对方已用该名在 Murmur 注册证书，还需在 Murmur 侧解除注册
  （SuperUser），否则其证书仍可进语音——验码只管「首次绑定」这一关。
- 管理员码 `admin: true` 仅是返回标志，启动器据此显示管理功能；
  Murmur 侧踢人权限仍需把对应注册账号加入 Murmur `admin` 组（后续步骤）。

## 已知限制

- 锁定/限速状态在内存，服务重启即清零（小社群可接受）。
- 验码通过 ≠ 已防冒充：防冒充靠 Murmur 证书注册 + ACL（`auth` 组），
  尚未配置，见方案 M3。
- 码表改动需重启服务才生效（启动时加载）。
