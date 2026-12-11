# FMO Audit Service (FAS)

## 为什么要FAS服务：

FMO 4.0 的目标只有一句话：让"身份可信"和"网络开放"同时成立。它用三层 PKI 信任链（Root CA → 中间机构 → 用户证书）把"这个呼号确实经过核验"变成一份任何设备都能独立数学验证的数字证明。每个边缘台站自己携带可验证的呼号身份——不再依赖中心告诉你"谁是谁"。这就是 FMO 与传统网络对讲的分水岭：先有台站、先有呼号，再自然形成通联，服务器不是房间，而是临时频点。4.0 的证书体系解决的是认证层：连接时"你是谁"可以被验证。但认证可信 ≠ 数据可信——数据包里的包头是明文声明，不带签名（音频流无法逐包签名，带宽不允许）。这就留下一个攻击面：攻击者用自己的合法身份连上服务器，然后在数据包包头里写入别人的呼号/UID——冒充他人广播。认证层对此无能为力，因为连接身份本身是合法的。

因此我们发布了以MIT协议开源的FMO Audit Service 服务 FAS。

FAS服务就是 FMO 语音服务器的**审计与守护服务**：统计谁在说话、反查伪造数据包、黑名单管控、逐包核对身份并自动处置。

FMO 4.0 把认证（技术：证书链可验证）与责任（治理：行为归属具体个人）分为两个独立维度。审计工具就是责任维度的执行者：逐包比对"包头声明身份"与"连接身份"（认证服务端写入），把"身份不可伪造"从协议层落实到执行层。审计工具默认启用身份控制（最高保护）：包头与连接身份不一致=伪造，多个相同身份同时登陆=泄露，立即自动拉黑该连接身份（踢下线 + 禁连 + 留痕）。开放网络里攻击成本趋近于零，默认最高保护是唯一正确的选择。

除了以上基础保护外，FAS还提供如下功能：
- **排行榜**：按呼号聚合历史流量（字节/消息/包数），展开 clientid 明细，CSV 导出留档
- **主题统计**：FMO/RAW 发包时间轴（10 秒粒度，可切 1 分钟/5 分钟/1 小时），每桶 Top 呼号——配合投诉时间点反查干扰源
- **在线列表**：实时查看当前在线客户端（呼号/clientid/IP/连接时长/流量），60 秒刷新
- **身份控制**（默认启用）：逐包解析 FMO/RAW 包头（64 字节，含 UID/呼号），比对**包头声明身份**与**连接身份**——不一致即伪造，**立即自动拉黑**（踢下线 + 禁连 + 留痕）
- **黑名单**：拉黑/解封（永久或到期自动解除），操作留痕（谁、何时、原因）
- **身份审计**：KICK（身份不符）/ WARN（未知身份）/ FAIL（非法包）事件留证，可过滤查询
- **健康监控**：服务器资源（CPU/内存/磁盘/网络）+ EMQX 节点状态（连接数/消息速率/告警）
- **OTA 升级**：页面一键检查更新并自动替换重启

技术特性：单文件自包含二进制（内置 .NET 运行时 + SQLite），零依赖；主题统计 10 秒 / 呼号统计 1 分钟精度，保留 30 天自动清理；支持 EMQX 5.1+，不支持 6.x 商业版本；也提供 Docker 镜像（`linux/amd64` / `linux/arm64`），Docker Compose 一键部署，数据持久化，非 root 容器运行，镜像式更新

## 快速开始

### Linux（推荐）

```bash
curl -fsSL https://bg5esn.com/share/fmo/fas-installer/install.sh | sudo bash
```

安装到 `/opt/fmo-fas/`，注册 systemd 服务 `fmo-fas`（专用低权限用户运行，开机自启，OTA 更新自动重启）。

### Windows

推荐使用官方安装脚本（自动下载最新版，注册计划任务开机自启）：

```powershell
irm https://bg5esn.com/share/fmo/fas-installer/install.ps1 -OutFile "$env:TEMP\fas-install.ps1"; iex (Get-Content "$env:TEMP\fas-install.ps1" -Raw -Encoding UTF8)
```

安装到 `%LOCALAPPDATA%\FMOAuditService\`；或解压 zip 双击 `fmo-audit-service.exe` 直接运行。访问 `http://<服务器IP>:9527`。

### Docker Compose

> FAS 也可作为 **fmo-server-suite**（SAS + EMQX + FAS 的 Docker Compose 一体化部署方案）的一部分运行，该方案会自动配置 EMQX 连接、API Key / Secret、connector / rule。本节描述的是独立部署方式。

镜像面向已有的独立 EMQX 服务，不会随 Compose 启动 EMQX；`fas-data` 卷持久化 SQLite 数据库、FAS 配置、管理员账户、审计记录、黑名单和 EMQX 凭据。开箱即用，无需预先传参：

```bash
docker compose up -d
```

访问 `http://<服务器IP>:9527`，与非 Docker 部署一致：设置管理员账号（首次强制）→ 配置页填入 EMQX 地址 + API Key / Secret → 按需启用主题统计与身份控制。

如需命令行配置（等价于 `--configure`），带上环境变量执行：

```bash
docker exec -e EMQX_URL=<地址> -e EMQX_API_KEY=<key> -e EMQX_API_SECRET=<secret> \
  fmo-audit dotnet fmo-audit-service.dll --configure
docker compose restart fas
```

反代场景需要设置 `EMQX_MONITOR_TRUST_PROXY=1`（仅用于可信反向代理），可在 `docker-compose.yml` 的 `environment` 中添加。

卷 `fas-data` 不要删除，除非要完全重置 FAS；删除后管理员账号、EMQX 配置、审计与黑名单数据都会丢失。

更新镜像（Docker 部署禁止应用自身替换二进制，页面/CLI 的 OTA 更新在容器内会提示改用此方式）：

```bash
docker compose pull
docker compose up -d
```

两个命令完成镜像拉取与容器重建；单实例部署重建期间会有短暂连接中断，非零中断更新。

容器默认设置 `TZ=Asia/Shanghai`；需要其他时区时用 `TZ=UTC docker compose up -d` 覆盖。FAS 按服务器本地时间存储审计与统计数据，时区不正确会导致按时间范围查询偏移。

### 子路径部署（nginx）

前端资源使用相对路径，可以挂在域名子路径下，例如 `http://fmo.example.com/fas/index.html`：

```nginx
location /fas/ {
    proxy_pass http://127.0.0.1:9527/;
}
```

`proxy_pass` 末尾的 `/` 不能省略，它负责剥离 `/fas/` 前缀。访问时必须使用 `/fas/` 或 `/fas/index.html`；`/fas`（无尾斜杠）不会命中该 location，如需支持可补：

```nginx
location = /fas { return 301 /fas/; }
```

`--configure` 时用 `FAS_HOST` 指定 webhook 的主机名（只填主机名或 IPv4，不能带协议、端口、路径）：

```bash
FAS_HOST=fmo.example.com \
EMQX_URL=http://<EMQX地址> \
EMQX_API_KEY=<key> \
EMQX_API_SECRET=<secret> \
fmo-audit-service --configure
```

`EMQX_MONITOR_WEBHOOK_URL` 优先级高于 `FAS_HOST`；需要 HTTPS 或自定义路径时用前者。HTTPS 反代还需设置 `EMQX_MONITOR_TRUST_PROXY=1`。

### 首次配置

1. 访问 `http://<服务器IP>:9527`，设置管理员账号（首次强制）
2. 配置页填入 EMQX 地址（如 `http://192.168.1.100:18083`）+ API Key / Secret（EMQX Dashboard → 系统设置 → API 密钥 → 创建）
3. 启用主题统计：填主题（默认 `FMO/RAW`），自动在 EMQX 上配置规则引擎
4. 身份控制默认启用（最高保护）——包头与连接身份不一致的发送者会被自动拉黑

**或命令行配置（替代步骤 2-3，适合批量部署/无浏览器环境）**：

```bash
# 环境变量方式（推荐，Secret 不进 shell history）
EMQX_URL=http://<EMQX地址> \
EMQX_API_KEY=<key> \
EMQX_API_SECRET=<secret> \
EMQX_MONITOR_DB=/opt/fmo-fas/fmo-audit-service.db \
fmo-audit-service --configure
```

自动完成：验证连接 → 保存配置 → 设置主题统计 bridge（分步日志输出，失败退出码 1）。
⚠️ Linux systemd 部署必须带 `EMQX_MONITOR_DB=/opt/fmo-fas/fmo-audit-service.db`（服务 unit 的 db 路径），否则配置写进默认数据目录、服务读不到。

webhook 地址默认自动探测本机出口 IP，Docker/容器场景该 IP 不稳定，应显式指定 `EMQX_MONITOR_WEBHOOK_URL`，例如：

```bash
EMQX_URL=http://emqx:18083 \
EMQX_API_KEY=<key> \
EMQX_API_SECRET=<secret> \
EMQX_MONITOR_DB=/data/fmo-audit-service.db \
EMQX_MONITOR_WEBHOOK_URL=http://fas:9527/api/ingest \
fmo-audit-service --configure
```

`EMQX_MONITOR_WEBHOOK_URL` 必须是完整的 `http://` 或 `https://` URL；只想覆盖主机名时用 `FAS_HOST`（优先级低于 `EMQX_MONITOR_WEBHOOK_URL`）。

## 反查伪造数据包

1. 收到投诉 → 主题统计 → 选时间范围 → 时间轴 hover 查看每 10 秒谁发得多
2. 展开呼号查看 clientid 明细，确认设备，导出 CSV 留档
3. 排行榜 / 主题统计 / 在线列表 → 呼号行「拉黑」→ 原因 + 时长（永久或临时）→ 立即踢下线并禁止重连

### 证书指纹与审计通知

在线页的「证书指纹」显示当前连接在 EMQX 的根证书和用户证书指纹。身份审计页显示事件发生时保存的指纹，设备下线后仍可查。升级前的记录及缺少可信属性的事件显示「未提供」。

在「配置 → 审计通知」分别保存和测试 SMTP 与出站 Webhook。邮件可自动通知证书联系人，Webhook 按根启用。配置按根规则时，粘贴经 SAS 管理方核对的完整根指纹并填写备注。使用 FMO 的 SHA-256 指纹（43 位无填充 base64url）。新实例默认不外发。正式部署使用 SAS **v1.3.0+**，已有连接需要重新认证以带上证书属性。

入站桥的 SELECT 保留 broker 侧 `client_attrs`，请求体使用 `${.}` 将整个 SELECT 结果序列化为 JSON，同时发送 `X-Ingest-Token` 和固定请求头 `X-FAS-Audit-Attrs: 1`。EMQX 6.x 沿用手动配置的入站桥。支持 FAS 自动配置的版本可重新点击「启用主题统计」更新桥和规则。无标记的旧桥仍可本地审计。指纹、呼号和 UID 的可信来源是 SAS 写入 broker 的连接属性。

两条通道仅通知已落库、CRC 有效且认证身份与报文身份不一致的 `FMO/RAW` 事件，要求有效的根和用户指纹。Webhook 还要求该根的显式规则。身份控制开关只控制自动封禁。

#### 邮件配置接管

已经使用 `FAS_AUDIT_MAIL_*` 的部署会继续按原配置发信，页面显示「环境变量」来源。「导入并切换」会一次性复制并接管完整配置。网页保存后立即生效，关闭状态跨重启保留。两个来源各自提供整份配置。

网页 SMTP 设置默认用邮箱格式的登录账号作为发件地址。使用无需登录的中继、非邮箱格式的账号，或服务商允许单独设置发件地址时，可以填写发件地址。密码字段可使用 SMTP 授权码或应用专用密码。加密方式默认按端口选择，465 或 994 使用直连 TLS，其余端口要求 STARTTLS。自定义端口或已有手动加密配置时，可在高级选项中调整。不加密仅供无需登录的可信中继使用。测试显示「SMTP 已接收」时，表示服务器已接受邮件并负责后续投递。

以下变量供沿用环境配置的实例使用。

| 变量 | 值 |
|---|---|
| `FAS_AUDIT_MAIL_ROUTES` | JSON 对象，键为根证书的完整 FMO SHA-256 指纹（43 位无填充 base64url）。值为指定邮箱，或 JSON `null`（不带引号），表示允许用证书联系人收件。未列出的根不发信。 |
| `FAS_AUDIT_MAIL_SERVER` | 邮件中显示的报告节点名称（自选公开名称） |
| `FAS_AUDIT_MAIL_FROM` | 发件邮箱 |
| `FAS_AUDIT_MAIL_SMTP_HOST` | SMTP 中继主机 |
| `FAS_AUDIT_MAIL_SMTP_PORT` | 默认 `587` |
| `FAS_AUDIT_MAIL_SMTP_STARTTLS` | 默认 `1`，要求 STARTTLS；`0` 仅用于可信本地中继，且不允许发送凭据。环境变量模式使用 STARTTLS，465 直连 TLS 请通过网页配置 |
| `FAS_AUDIT_MAIL_SMTP_USER` / `FAS_AUDIT_MAIL_SMTP_PASSWORD` | 中继要求认证时同时设置，否则留空 |

新配置配好 SMTP 并开启邮件后，FAS 自动通知 SAS 信任根的有效证书联系人（根邮箱优先，其次是中间证书邮箱）。联系人缺失或无效时，才按事件的根指纹匹配可选的备用地址。已有或从环境导入的按根配置继续按原范围发送，管理员勾选扩大通知范围并保存后，才为未手工配置的根自动通知证书联系人。没有合法邮箱时继续本地审计。接管前，环境配置中的指定邮箱仍按原规则优先，JSON `null` 表示使用证书联系人。导入时原指定邮箱成为备用地址。SMTP 投递失败不改投其他地址。

#### systemd 配置示例

```sh
sudo install -d -m 0750 /etc/fmo-fas
sudo touch /etc/fmo-fas/audit-mail.env
sudo chmod 0600 /etc/fmo-fas/audit-mail.env
sudoedit /etc/fmo-fas/audit-mail.env
```

把下面内容填入文件，替换示例根指纹、邮箱和 SMTP 主机。中继不需要认证时保留最后两行注释；否则取消注释并同时填好用户名和密码。JSON 外层的单引号由 systemd 处理。

```ini
FAS_AUDIT_MAIL_ROUTES='{"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA":"audit@example.org","BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBA":null}'
FAS_AUDIT_MAIL_SERVER='My FMO node'
FAS_AUDIT_MAIL_FROM=fas@example.org
FAS_AUDIT_MAIL_SMTP_HOST=smtp.example.org
# FAS_AUDIT_MAIL_SMTP_USER=fas@example.org
# FAS_AUDIT_MAIL_SMTP_PASSWORD='replace-with-smtp-password'
```

运行 `sudo systemctl edit fmo-fas.service`，填入以下内容，再执行 `sudo systemctl restart fmo-fas.service`。可用 `sudo journalctl -u fmo-fas.service -n 50 --no-pager` 检查配置或投递错误。

```ini
[Service]
EnvironmentFile=/etc/fmo-fas/audit-mail.env
```

同一根和用户证书组合每 10 分钟窗口最多一封，每个 FAS 进程每窗口最多 20 封。邮件使用有界内存队列，投递尝试一次。若某根下的中继会以自身连接转发他人的 RAW，可保持该根通知关闭。

#### 出站 Webhook

每个 FAS 实例可保存一个 HTTPS 接收地址，支持内网及自定义端口。保存内网目标时需要确认，域名改指到新的内网地址后重新保存并确认。TLS 证书需要被 FAS 运行环境信任。服务器响应 `2xx` 表示接收成功。失败后最多重试三次，每次失败后依次等待 10、30、60 秒。关闭通道或移除根后，尚未开始的任务作废。重新启动会清空内存中的待投递及待重试任务，已保存的审计记录仍可查。

请求体为 UTF-8 JSON。`version` 为 `1`，`event_type` 为 `identity_mismatch` 或 `test`，`event_id` 在同一事件的各次尝试间保持一致。`observed_at` 是 UTC 事件时间。`authenticated` 和 `claimed` 各含 `callsign`、`uid`。指纹字段为 `root_fingerprint` 和 `user_fingerprint`，测试请求中为 `null`。

`X-FAS-Timestamp` 是十进制 Unix 秒数。`X-FAS-Signature` 为 `v1=` 加小写十六进制 HMAC-SHA256。使用配置中共享密钥的 UTF-8 字节，按顺序签名请求头时间戳的 ASCII 字节、单个点号及原始 HTTP 请求体。接收端应校验时间窗、以恒定时间比较签名，并用 `event_id` 幂等处理。

#### 通知密钥备份与恢复

网页保存的 SMTP 密码和签名密钥由 FAS 加密。密钥文件位于 SQLite 文件旁，名称为完整的数据库文件名加 `.audit-notifications.key`。Docker 将数据库和密钥文件放在持久卷，systemd 安装默认位于 `/opt/fmo-fas/`。分别安全备份同一实例的 SQLite 快照与密钥文件，恢复时配对放回，保留仅运行 FAS 的服务账号可读的权限。只恢复数据库时，携带密文的通道保持停用，直到配对恢复密钥或从网页重新录入凭据。

## 升级 / 卸载

| 操作 | 方式 |
|---|---|
| 升级 | 配置页「版本与更新」按钮（更新后 systemd / Windows 计划任务自动重启）；Linux 命令行 `sudo /opt/fmo-fas/fmo-audit-service --update`（systemd 自动重启；Windows CLI 手动升级后需 `Start-ScheduledTask fmo-fas`） |
| 卸载 | Linux: `curl -fsSL https://bg5esn.com/share/fmo/fas-installer/uninstall.sh \| sudo bash`；Windows: `irm https://bg5esn.com/share/fmo/fas-installer/uninstall.ps1 -OutFile "$env:TEMP\fas-uninstall.ps1"; iex (Get-Content "$env:TEMP\fas-uninstall.ps1" -Raw -Encoding UTF8)` |

## 环境变量

| 变量 | 默认 | 说明 |
|---|---|---|
| `EMQX_MONITOR_PORT` | 9527 | HTTP 监听端口 |
| `EMQX_MONITOR_DB` | 用户数据目录 | SQLite 数据库路径（如 `/opt/fmo-fas/fmo-audit-service.db`） |
| `EMQX_MONITOR_TRUST_PROXY` | - | 反代场景信任 `X-Forwarded-For` 计算客户端 IP（设为 1 启用） |
| `FAS_UPDATE_URL` | `https://bg5esn.com/share/fmo/fas.json` | OTA 更新元数据地址（自托管可覆盖） |
| `EMQX_URL` | - | 命令行配置（--configure）用：EMQX 地址 |
| `EMQX_API_KEY` | - | 命令行配置（--configure）用：API 密钥 Key |
| `EMQX_API_SECRET` | - | 命令行配置（--configure）用：API 密钥 Secret |
| `EMQX_MONITOR_WEBHOOK_URL` | - | 命令行配置（--configure）用：主题统计 bridge 的完整 webhook 地址，必须是 `http://` 或 `https://` 绝对 URL；优先级高于 `FAS_HOST`。不设置时自动探测本机出口 IP 拼 `http://<IP>:<PORT>/api/ingest`。Docker Compose 等容器动态 IP 场景应显式设置，例如 `http://fas:9527/api/ingest` |
| `FAS_HOST` | - | 命令行配置（--configure）用：只填主机名或 IPv4，覆盖自动探测的本机 IP；不能带协议、端口或路径。未设置 `EMQX_MONITOR_WEBHOOK_URL` 时生效 |

## 数据与备份

- 统计与审计数据保留 30 天自动清理；配置、管理员、黑名单留痕不清理
- 备份：`sqlite3 fmo-audit-service.db ".backup /backup/fas-$(date +%F).db"`（WAL 模式下不要直接复制文件）

## 开发者：打包发布

```bash
bash script/build-all.sh 2.0.13 tag     # 多平台单文件编译（版本 = git tag，自动写入 csproj）
bash script/gen-meta.sh                  # 生成 OTA 元数据 fas.json（版本取最近 tag）
```

- 产物在 `dist/`：`fmo-audit-service-<rid>.tar.gz/.zip`（固定名，各带 .sha256），源码包 `fmo-audit-service-v<版本>-src.tar.gz`
- 上传：产物 → `https://bg5esn.com/share/fmo/fas/v<版本>/`，`fas.json` → `https://bg5esn.com/share/fmo/fas.json`
- Windows 对应 PowerShell 版：`script/build-all.ps1` / `script/gen-meta.ps1`
- 要求：dotnet SDK + git；版本必须是干净语义版本（x.y.z）；打包前工作区无未提交改动

## 注意事项

- 数据按服务器本地时间存储，请确保服务器时区正确（`timedatectl set-timezone Asia/Shanghai`；Docker 部署默认 `TZ=Asia/Shanghai`，可用同名环境变量覆盖）
- 客户端在线不足 1 分钟（闪连即断）可能不被排行榜记录，属预期行为
- 安装/运维细节（Windows 服务、反向代理 HTTPS、EMQX 集群）见 [安装指南](docs/fas-install-guide.md)

## License

MIT
