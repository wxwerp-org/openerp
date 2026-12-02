# 订单同步：平台对接与验证指南

面向在本项目上做二次开发的人：说明各平台订单同步的当前状态、新增平台的做法、验证方法，以及联调中踩过的坑。通用的同步流程、任务状态与保存机制见 [开发文档](development.md#订单同步边界)。

## 平台状态

状态含义：**已入库验证** = 用真实店铺走完整同步（读取、解析、写入 Postgres），并检查了幂等；**仅读取验证** = 读到并解析了真实订单，没有走入库；**仅单元测试** = 字段按平台文档编写，没有真实店铺验证，首次联调须按真实返回核对。

| 平台 | 订单来源类 | 状态 | 备注 |
|---|---|---|---|
| Temu | `TemuOrderSource` | 已入库验证 | 备货单口径，没有买家与金额 |
| TemuPop | `TemuPopOrderSource` | 已入库验证 | 代理名是 `temupop`（不是 `temu`）；请求须带 `area`、`fulfillmentTypeList` |
| TikTok | `TikTokOrderSource` | 已入库验证 | 图片地址去掉 `idc` 参数；部分店铺需要旺销王侧补 `shop_cipher` |
| AliExpress | `AliExpressOrderSource` | 已入库验证 | 倒计时字段不入库 |
| Ozon | `OzonOrderSource` | 已入库验证 | 旺销王的 Ozon 代理没有 `content`，客户端已兼容 |
| Shopee | `ShopeeOrderSource` | 已入库验证 | |
| Voghion | `VoghionOrderSource` | 已入库验证 | 单店可达数千单，接口没有分页和时间范围 |
| Momo | `MomoOrderSource` | 已入库验证 | 大店读取偶发网关 504，客户端已重试 |
| AeRu | `AeRuOrderSource` | 已入库验证 | 数量可能是 `1.0`；排序字段须用 `OrderCreatedAt` |
| Lazada | `LazadaOrderSource` | 仅单元测试 | 真实读取曾被平台对应用限流，未能验证 |
| Takealot | `TakealotOrderSource` | 仅单元测试 | 真实读取被平台侧 Cloudflare 拦截（HTTP 403），未能验证 |
| Daraz、Noon、Yandex、Yahoo、Sugumart、TemuLocal、Wish、Etsy | 各自的 `*OrderSource` | 仅单元测试 | 没有可用的授权店铺，未做真实联调 |

没有平台接口的平台（如 Amazon、Shopify、eBay）无法接入订单同步，店铺在「订单同步」页会列出，但不能同步。

## 新增一个平台

1. 在旺销王仓库的 `wxw.Api/wwwroot/open-api/apiSchemas/platform/<平台>/` 找订单列表（需要时还有订单详情）API，弄清分页方式、时间范围、状态、站点/区域参数、金额单位、商品行字段和平台报错格式。
2. 在 `OpenERP.Api/Orders/Sources/` 实现 `IPlatformOrderSource`（参考已验证的平台）。`PlatformName` 必须与店铺目录里的 `Shops.Platform` 完全一致；代理名（`/open-api/agent/{平台}/invoke` 里的 `{平台}`）以旺销王为准，与平台名可能不同。
3. 在 `OpenERP.Api/Program.cs` 注册：`AddTransient<XxxOrderSource>()`，再 `AddTransient<IPlatformOrderSource>(…)` 指向它。
4. 新增 `OpenERP.Api.Tests/<平台>OrderSourceTests.cs`，至少覆盖：正常、分页、空结果、平台报错、字段缺失被跳过、时间戳格式、授权失效提示。
5. 真实联调（见下），通过后更新本页状态表。

## 验证方法

### 先只读，再入库

1. **只读验证**：用 `OpenERP.DebugTool`（见 [联调工具](development.md#联调工具)）带 AccessToken 直接调平台接口，或反射调用订单来源的 `ReadOrdersAsync`，核对解析出的订单号、状态、时间、金额、商品行。这一步不需要登录、不写库。
2. **入库验证**：为每个平台建一个独立的临时 Postgres 数据库，走真实的订单来源、`OrderSyncJobs` 和 `OrderStore`，依次检查：
   - 第一次同步：新增数等于读取数减跳过数，`Orders`、`PlatformOrders`、`OrderLines` 的行数与读取结果一致。
   - 第二次同步：**必须全部「未变」**，新增和更新都是 0。
   - 手工改动库里一单后再同步：恰好更新 1 单。
3. **系统里同步**：在系统中绑定对应账号的 Token，同步授权店铺目录后，在「订单同步」页逐店同步，再到「订单列表」按平台订单号查单。

### 选店铺的注意事项

- 测试 sid 从店铺目录或 `Shops` 表里选，不要猜；挑授权状态有效（`IsTokenOk` 为真）的店铺。
- 同一个旺销王账号下，同一平台往往有授权失效的店铺，读取前先看授权状态。
- 旺销王账号需要有**平台接口（开放高级接口）**权限，低会员等级的账号会直接返回"会员等级不支持"，与代码无关。
- 平台自己的限流或风控（例如应用级限流、Cloudflare 拦截）会让真实读取失败，等解封或换店铺再试，先别急着改代码。

## 联调中踩过的坑

幂等是最容易出问题的地方：只要有一个字段每次读取都不同，同一订单每次同步都会被当成「已变化」。

| 现象 | 原因 | 处理 |
|---|---|---|
| 二次同步仍有大量「更新」 | 订单详情里带随时间递减的倒计时字段（如 AliExpress 的 `timeout_left_time`、`left_send_good_day/hour/min`） | 来源类里不保存这类字段 |
| 二次同步全部「更新」 | 商品图片地址的查询串每次不同（如 TikTok 的 `idc`，CDN 机房标识） | 规范化地址，去掉与图片身份无关的参数 |
| 订单被跳过，原因「商品数量格式不正确」 | 平台把数量写成 `1.0` | `PlatformJson.Number` 现在接受整数值的小数，`1.5`、负数仍视为无效 |
| 平台参数校验失败 | 参数取值不对（如 AeRu 排序字段须是 `OrderCreatedAt`） | 先用 DebugTool 看平台返回的校验信息 |
| 读取到一半返回 HTTP 504 | 大店铺读取时旺销王网关偶发 502/503/504 | `PlatformAgentApiClient` 对这三种状态码最多重试 2 次 |
| 平台响应被判「格式不正确」 | 旺销王把平台响应放在 JSON 字符串里，或 Ozon 代理没有 `content` | 客户端已还原；新平台遇到时在来源类里按实际结构解包 |
| 平台报错信息丢失 | 客户端对上游错误做了通用改写 | 需要看原始报错时用 `PlatformApiDebugTool` |
| 时间戳被丢弃 | 平台给的是 13 位毫秒时间戳 | 统一用 `PlatformJson.EpochSeconds`（兼容 10 位和 13 位） |

判断一个字段会不会让订单「每次都变」：对同一店铺连续读取两次并对比输出，再隔几分钟读一次——只在隔了一段时间后才变化的字段（倒计时、签名、临时地址），都应该排除或规范化。

## 安全约定

- AccessToken 只在进程内或环境变量里使用，不写进文件、不提交、不放进日志和报告；DebugTool 的输出已对令牌脱敏。
- 联调产物（响应样本、日志、临时验证用的测试）放在仓库根的 `temp/`，该目录已被 `.gitignore` 忽略，不要提交。
- 真实店铺的订单含买家姓名、地址、电话，样本不要放进文档、Issue 或 PR。
