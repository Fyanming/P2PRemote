using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace P2PRemote.App.Views;

public partial class AgreementWindow : Window
{
    private const string AgreementText = """
        P2PRemote 用户协议（占位示例 · 待法务确认）

        1. 服务说明
        P2PRemote 是一款点对点（P2P）远程桌面协助软件。本软件在您与其他设备之间建立端到端的加密直连或中继连接，用于远程桌面查看与协助。认证/打洞/中继服务由运营方部署的服务端提供。

        2. 账号与设备
        2.1 您应使用合法注册的账号登录，并妥善保管账号密码与本机连接密码。
        2.2 注册在本账号下的设备由您负责管理；移除设备后该设备将无法通过本账号发起或接受远控。
        2.3 禁止将本软件用于未经授权的远程访问、恶意控制或任何违法违规用途；由此产生的后果由使用者自行承担。

        3. 连接与授权
        3.1 同账号设备间连接默认免密授权；跨账号连接需要目标设备的连接密码或被控端确认（Ask 策略）。
        3.2 会话过程中的输入注入、剪贴板同步、文件传输与端口映射能力可在设置页开启/关闭，请根据实际需要配置。

        4. 免责声明
        因不可抗力、服务端维护、网络故障等原因导致服务中断或数据延迟的，运营方不承担责任。本软件按“现状”提供。

        5. 协议变更与终止
        本协议条款可能随版本更新调整，请以发布版本中的正式文本为准。您可随时停止使用本软件并注销账号。
        """;

    private const string PrivacyText = """
        P2PRemote 隐私政策（占位示例 · 待法务确认）

        1. 我们收集的信息
        1.1 账号信息：注册与登录所需的用户名、密码（仅以不可逆摘要形式存储于服务端）。
        1.2 设备信息：设备码、设备凭证、设备自定义名称、收藏与连接历史（用于设备管理）。
        1.3 诊断信息：仅在您主动导出诊断包时收集，且导出内容经过脱敏处理（不包含密码、密钥、票据、剪贴板内容与按键内容）。

        2. 信息的使用
        收集的信息仅用于提供登录鉴权、设备发现、连接协商、自动更新与问题排查，不用于广告或对外共享。

        3. 数据的存储与传输
        3.1 远控会话数据（视频、输入、剪贴板、文件）经端到端加密的 ARQ 可靠 UDP 信道在设备间直连传输，不经过第三方服务器；仅在直连失败且您开启中继回退时经自部署中继转发（中继不解析内容）。
        3.2 本机设置与设备元数据保存在本机 %LocalAppData%\P2PRemote\ 目录；服务端仅保存账号、设备注册关系与必要的管理数据。

        4. 您的权利
        您可以随时在客户端内重命名、移除设备、清除历史并退出登录；注销账号后服务端将删除对应的设备注册信息。

        5. 政策变更
        本政策可能随版本更新调整，请以发布版本中的正式文本为准。
        """;

    public AgreementWindow()
    {
        InitializeComponent();
        Owner = Application.Current?.MainWindow;
        ShowAgreement();
    }

    private void ShowAgreement()
    {
        ContentText.Text = AgreementText;
        AgreementTab.Foreground = (Brush)FindResource("Brush.Brand600");
        AgreementTab.TextDecorations = TextDecorations.Underline;
        PrivacyTab.Foreground = (Brush)FindResource("Brush.Text4");
        PrivacyTab.TextDecorations = null;
        Title = "用户协议";
    }

    private void ShowPrivacy()
    {
        ContentText.Text = PrivacyText;
        PrivacyTab.Foreground = (Brush)FindResource("Brush.Brand600");
        PrivacyTab.TextDecorations = TextDecorations.Underline;
        AgreementTab.Foreground = (Brush)FindResource("Brush.Text4");
        AgreementTab.TextDecorations = null;
        Title = "隐私政策";
    }

    private void OnAgreementTabDown(object sender, MouseButtonEventArgs e) => ShowAgreement();

    private void OnPrivacyTabDown(object sender, MouseButtonEventArgs e) => ShowPrivacy();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
