namespace SolarWin.Helpers;

/// <summary>
/// Intro decks shipped with the app: the first-run welcome tour plus one deck per release.
/// Add a new deck here whenever a version ships — <c>IntroContentTests</c> fails when the
/// current release has none.
/// </summary>
public static class IntroContent
{
    public static IntroCatalog Catalog { get; } = new((IntroDeck[])
    [
        new IntroDeck(
            IntroDeck.WelcomeId,
            "欢迎使用 SolarWin",
            (IntroSlide[])[
                new IntroSlide("Home", "欢迎使用 SolarWin", "首页动态、聊天、帖子、钱包、天气和 AI 都集中在左侧导航，一个窗口里就能切换。"),
                new IntroSlide("Message", "聊天与加密", "私聊和群聊支持 MLS 端到端加密；顶部搜索框可以同时搜用户名和本地聊天记录，引用块可点击跳回原消息。"),
                new IntroSlide("Bullets", "数据中心", "按会话查看消息趋势、活跃热力图和词云，聊天活跃度一目了然。"),
                new IntroSlide("Library", "更多工具", "天气、AI、文件、通知、钱包和点餐都在导航里，需要时再打开。"),
                new IntroSlide("Setting", "随时回看", "在「设置 → 高级与关于」里可以重看这份介绍；应用启动时会自动检查新版本。"),
            ]),
        new IntroDeck(
            IntroDeck.WhatsNewId("2.0.7"),
            "2.0.7 更新了什么",
            (IntroSlide[])[
                new IntroSlide("Refresh", "首页秒开", "首页各分区按账号做了磁盘快照缓存（保留 14 天）：冷启动先显示上次的内容，再由网络结果替换。"),
                new IntroSlide("ViewAll", "首页布局重构", "分区卡片的计数和空状态更稳定，加载中不再闪现「暂无数据」；成长详情面板可以展开和收起。"),
                new IntroSlide("SolidStar", "版本 2.0.7", "本次更新就到这里，之后每次升级都会在这里介绍新功能。"),
            ]),
        new IntroDeck(
            IntroDeck.WhatsNewId("2.0.8"),
            "2.0.8 更新了什么",
            (IntroSlide[])[
                new IntroSlide("Shop", "原版钱包能力补齐", "钱包页还原原版设计与全套功能：支持创建/领取/募捐支票、币种兑换、订单与账单支付、收款二维码及余额显隐切换。"),
                new IntroSlide("Pictures", "帖子多图画廊与翻译", "帖子与评论多图预览现已支持左右按钮及键盘方向键连续翻页；新增贴纸解析渲染与帖子一键 AI 翻译。"),
                new IntroSlide("Send", "聊天互动与提醒分级", "聊天支持丰富的复合卡片与附件发送、按房间通知提醒分级，并可在 AI 对话中按需授权读取本地聊天上下文。"),
                new IntroSlide("SolidStar", "版本 2.0.8", "本次更新就到这里，之后每次升级都会在这里介绍新功能。"),
            ]),
        new IntroDeck(
            IntroDeck.WhatsNewId("2.0.9"),
            "2.0.9 更新了什么",
            (IntroSlide[])[
                new IntroSlide("Message", "聊天秒开与数据库加速", "会话切换支持 0ms 解锁输入框与 5 路元数据并行加载；本地聊天库采用冷热拆表与整型时间索引，数据中心统计与历史重同步大幅提速。"),
                new IntroSlide("Refresh", "点餐菜单离线秒开", "瑞幸点餐支持按账号隔离的门店菜单本地秒开缓存，并引入跨门店词典定向探测大幅减少新门店首次加载请求数。"),
                new IntroSlide("ProtectedDocument", "全量稳定性与多账号安全加固", "统一加固命令异常与弹窗并发互斥、多账号切换/移除隔离、MLS 加密会话恢复与通知前台精准识别。"),
                new IntroSlide("SolidStar", "版本 2.0.9", "本次更新就到这里，之后每次升级都会在这里介绍新功能。"),
            ]),
        new IntroDeck(
            IntroDeck.WhatsNewId("2.0.10"),
            "2.0.10 更新了什么",
            (IntroSlide[])[
                new IntroSlide("Refresh", "升级至 .NET 11 与 Windows App SDK 2.7", "运行时与工具链全面迁至 .NET 11（C# 15 / EF Core 11）与 Windows App SDK 2.7.2，并升级全部 NuGet 依赖至最新稳定版。"),
                new IntroSlide("Audio", "音视频与 MCP 生态焕新", "完成 NAudio 3.4 API 适配（WaveOut / WaveIn / Span 读取），并跟进 LiveKit 1.0、MCP 2.5、LiveCharts 2.2、H.NotifyIcon 2.4 与 QRCoder 1.10。"),
                new IntroSlide("Accept", "构建警告全面清零", "替换 EF Core 11 过时 FromSqlInterpolated，缓存仓库链接并补齐 32 处集合表达式显式类型，实现全仓零警告编译。"),
                new IntroSlide("SolidStar", "版本 2.0.10", "本次更新就到这里，之后每次升级都会在这里介绍新功能。"),
            ]),
    ]);
}
