'由于包含加解密等安全信息，本文件中的部分代码已被删除

Friend Module ModSecret

    '标注 PCL 的不同分支，仅用于替换标记
    Public Const VersionBranchMain As String = "OpenSource"
    '在开源版的注册表与常规版的注册表隔离，以防数据冲突
    Public Const RegFolder As String = "PCLDebug"
    '用于微软登录的 ClientId
    Public OAuthClientId As String = If(Environment.GetEnvironmentVariable("PCL_MS_CLIENT_ID"), "")
    'CurseForge API Key
    Public CurseForgeAPIKey As String = If(Environment.GetEnvironmentVariable("PCL_CURSEFORGE_API_KEY"), "")
    '用于匿名数据收集的腾讯云日志服务上报 URL，形如 https://{region}.cls.tencentcs.com/track?topic_id={topic_id}
    Public Const ClsBaseUrl As String = ""

#Region "网络鉴权"

    Friend Function SecretCdnSign(UrlWithMark As String) As String
        If Not UrlWithMark.EndsWithF("{CDN}") Then Return UrlWithMark
        Return UrlWithMark.Replace("{CDN}", "").Replace(" ", "%20")
    End Function
    ''' <summary>
    ''' 设置 Headers 的 UA、Referer。
    ''' </summary>
    Friend Sub SecretHeadersSign(Url As String, ByRef Req As HttpRequestMessage, Optional SimulateBrowserHeaders As Boolean = False)
        If Not Req.Headers.UserAgent.Any Then
            If Url.Contains("baidupcs.com") OrElse Url.Contains("baidu.com") Then
                Req.Headers.Add("User-Agent", "LogStatistic")  '#4951
            ElseIf SimulateBrowserHeaders Then
                Req.Headers.Add("User-Agent", $"PCL2/{VersionBaseNameAscii}.{CInt(BuildType)} Mozilla/5.0 AppleWebKit/537.36 Chrome/63.0.3239.132 Safari/537.36")
            Else
                Req.Headers.Add("User-Agent", $"PCL2/{VersionBaseNameAscii}.{CInt(BuildType)}")
            End If
        End If
        If Not SimulateBrowserHeaders Then Req.Headers.Add("Referer", $"http://{VersionCode}.open.pcl2.server/")
        If Url.Contains("api.curseforge.com") OrElse Url.Contains("forgecdn.net") Then Req.Headers.Add("x-api-key", CurseForgeAPIKey)
    End Sub

#End Region

#Region "主题"

    Public Color1 As New MyColor(52, 61, 74)
    Public Color2 As New MyColor(11, 91, 203)
    Public Color3 As New MyColor(19, 112, 243)
    Public Color4 As New MyColor(72, 144, 245)
    Public Color5 As New MyColor(150, 192, 249)
    Public Color6 As New MyColor(213, 230, 253)
    Public Color7 As New MyColor(222, 236, 253)
    Public Color8 As New MyColor(234, 242, 254)
    Public ColorBg0 As New MyColor(150, 192, 249)
    Public ColorBg1 As New MyColor(190, Color7)
    Public ColorGray1 As New MyColor(64, 64, 64)
    Public ColorGray2 As New MyColor(115, 115, 115)
    Public ColorGray3 As New MyColor(140, 140, 140)
    Public ColorGray4 As New MyColor(166, 166, 166)
    Public ColorGray5 As New MyColor(204, 204, 204)
    Public ColorGray6 As New MyColor(235, 235, 235)
    Public ColorGray7 As New MyColor(240, 240, 240)
    Public ColorGray8 As New MyColor(245, 245, 245)
    Public ColorSemiTransparent As New MyColor(1, Color8)

    Public ThemeNow As Integer = -1
    Public ColorHue As Integer = 210, ColorSat As Integer = 85, ColorLightAdjust As Integer = 0, ColorHueTopbarDelta As OneOf(Of Integer, Integer()) = 0
    Public ThemeDontClick As Integer = 0

    Public Sub ThemeRefresh(Optional NewTheme As Integer = -1)
        Try
            If ThemeNow = NewTheme AndAlso NewTheme >= 0 Then Return
            If NewTheme >= 0 Then ThemeNow = NewTheme

            Color1 = New MyColor().FromHSL2(ColorHue, ColorSat * 0.2, 25 + ColorLightAdjust * 0.3)
            Color2 = New MyColor().FromHSL2(ColorHue, ColorSat, 45 + ColorLightAdjust)
            Color3 = New MyColor().FromHSL2(ColorHue, ColorSat, 55 + ColorLightAdjust)
            Color4 = New MyColor().FromHSL2(ColorHue, ColorSat, 65 + ColorLightAdjust)
            Color5 = New MyColor().FromHSL2(ColorHue, ColorSat, 80 + ColorLightAdjust * 0.4)
            Color6 = New MyColor().FromHSL2(ColorHue, ColorSat, 91 + ColorLightAdjust * 0.1)
            Color7 = New MyColor().FromHSL2(ColorHue, ColorSat, 95)
            Color8 = New MyColor().FromHSL2(ColorHue, ColorSat, 97)
            ColorBg0 = Color4 * 0.4 + Color5 * 0.4 + ColorGray4 * 0.2
            ColorBg1 = New MyColor(190, Color7)

            ColorSemiTransparent = New MyColor(1, Color8)
            Application.Current.Resources("ColorBrush1") = New SolidColorBrush(Color1)
            Application.Current.Resources("ColorBrush2") = New SolidColorBrush(Color2)
            Application.Current.Resources("ColorBrush3") = New SolidColorBrush(Color3)
            Application.Current.Resources("ColorBrush4") = New SolidColorBrush(Color4)
            Application.Current.Resources("ColorBrush5") = New SolidColorBrush(Color5)
            Application.Current.Resources("ColorBrush6") = New SolidColorBrush(Color6)
            Application.Current.Resources("ColorBrush7") = New SolidColorBrush(Color7)
            Application.Current.Resources("ColorBrush8") = New SolidColorBrush(Color8)
            Application.Current.Resources("ColorBrushBg0") = New SolidColorBrush(ColorBg0)
            Application.Current.Resources("ColorBrushBg1") = New SolidColorBrush(ColorBg1)
            Application.Current.Resources("ColorObject1") = CType(Color1, Color)
            Application.Current.Resources("ColorObject2") = CType(Color2, Color)
            Application.Current.Resources("ColorObject3") = CType(Color3, Color)
            Application.Current.Resources("ColorObject4") = CType(Color4, Color)
            Application.Current.Resources("ColorObject5") = CType(Color5, Color)
            Application.Current.Resources("ColorObject6") = CType(Color6, Color)
            Application.Current.Resources("ColorObject7") = CType(Color7, Color)
            Application.Current.Resources("ColorObject8") = CType(Color8, Color)
            Application.Current.Resources("ColorObjectBg0") = CType(ColorBg0, Color)
            Application.Current.Resources("ColorObjectBg1") = CType(ColorBg1, Color)
            ThemeRefreshMain()
        Catch ex As Exception
            Logger.Error(ex, "刷新主题颜色失败", LogBehavior.Toast)
        End Try
    End Sub
    Public Sub ThemeRefreshMain()
        RunInUi(
        Sub()
            If Not FrmMain.IsLoaded Then Return
            '顶部条背景
            Dim Brush = New LinearGradientBrush With {.EndPoint = New Point(1, 0), .StartPoint = New Point(0, 0)}
            Dim Deltas = ColorHueTopbarDelta.Switch(Function(d) New Integer() {-d, 0, d}, Function(d) d)
            Brush.GradientStops.Add(New GradientStop With {.Offset = 0, .Color = New MyColor().FromHSL2(ColorHue + Deltas(0), ColorSat, 48 + ColorLightAdjust)})
            Brush.GradientStops.Add(New GradientStop With {.Offset = 0.5, .Color = New MyColor().FromHSL2(ColorHue + Deltas(1), ColorSat, 54 + ColorLightAdjust)})
            Brush.GradientStops.Add(New GradientStop With {.Offset = 1, .Color = New MyColor().FromHSL2(ColorHue + Deltas(2), ColorSat, 48 + ColorLightAdjust)})
            FrmMain.PanTitle.Background = Brush
            FrmMain.PanTitle.Background.Freeze()
            '主页面背景
            If Settings.Get(Of Boolean)("UiBackgroundColorful") Then
                Brush = New LinearGradientBrush With {.EndPoint = New Point(0.1, 1), .StartPoint = New Point(0.9, 0)}
                Brush.GradientStops.Add(New GradientStop With {.Offset = -0.1, .Color = New MyColor().FromHSL2(ColorHue - 15, ColorSat * 0.8, 91)})
                Brush.GradientStops.Add(New GradientStop With {.Offset = 0.4, .Color = New MyColor().FromHSL2(ColorHue, ColorSat * 0.8, 91)})
                Brush.GradientStops.Add(New GradientStop With {.Offset = 1.1, .Color = New MyColor().FromHSL2(ColorHue + 15, ColorSat * 0.8, 91)})
                FrmMain.PanForm.Background = Brush
            Else
                FrmMain.PanForm.Background = New MyColor(245, 245, 245)
            End If
            FrmMain.PanForm.Background.Freeze()
        End Sub)
    End Sub
    Friend Sub ThemeCheckAll(EffectSetup As Boolean)
    End Sub
    Friend Function ThemeCheckOne(Id As Integer) As Boolean
        Return True
    End Function
    Friend Function ThemeUnlock(Id As Integer, Optional ShowDoubleHint As Boolean = True, Optional UnlockHint As String = Nothing) As Boolean
        Return False
    End Function

#End Region

#Region "更新"

    ''' <summary>
    ''' 点分数字版本比较（兼容 -test / -beta 等预发布后缀）：
    ''' A 大于 B 返回正数，相等返回 0，小于返回负数。空段 / 非法段按 0 处理。
    ''' 主版本号相同时，正式版大于带预发布后缀的版本（如 1.4.3 &gt; 1.4.3-test &gt; 1.4.2）。
    ''' </summary>
    Private Function NeoLCompareVersion(A As String, B As String) As Integer
        Dim CoreA As String = "", PreA As String = ""
        Dim CoreB As String = "", PreB As String = ""
        NeoLSplitVersion(A, CoreA, PreA)
        NeoLSplitVersion(B, CoreB, PreB)
        Dim PartsA = CoreA.Split("."c), PartsB = CoreB.Split("."c)
        For i = 0 To Math.Max(PartsA.Length, PartsB.Length) - 1
            Dim NumA = 0, NumB = 0
            If i < PartsA.Length Then Integer.TryParse(PartsA(i).Trim, NumA)
            If i < PartsB.Length Then Integer.TryParse(PartsB(i).Trim, NumB)
            If NumA <> NumB Then Return NumA.CompareTo(NumB)
        Next
        If PreA = "" AndAlso PreB = "" Then Return 0
        If PreA = "" Then Return 1
        If PreB = "" Then Return -1
        Return String.Compare(PreA, PreB, StringComparison.OrdinalIgnoreCase)
    End Function

    Private Sub NeoLSplitVersion(Version As String, ByRef Core As String, ByRef PreRelease As String)
        Dim Raw As String = If(Version, "").Trim()
        Dim PlusIdx As Integer = Raw.IndexOf("+"c)
        If PlusIdx >= 0 Then Raw = Raw.Substring(0, PlusIdx)
        Dim DashIdx As Integer = Raw.IndexOf("-"c)
        If DashIdx >= 0 Then
            Core = Raw.Substring(0, DashIdx).Trim()
            PreRelease = Raw.Substring(DashIdx + 1).Trim()
        Else
            Core = Raw
            PreRelease = ""
        End If
    End Sub

    ''' <summary>
    ''' 远端 config.json 的 launcher.latestVersion 是否比本地 NeoLBuildVersion 新。
    ''' </summary>
    Public Function NeoLHasLauncherUpdate() As Boolean
        Try
            Return NeoLCompareVersion(RemoteConfig.Current.Launcher.LatestVersion, NeoLBuildVersion) > 0
        Catch ex As Exception
            Logger.Warn(ex, "检查启动器更新失败")
            Return False
        End Try
    End Function

    Friend Sub UpdateCheckByButton()
        RunInNewThread(
        Sub()
            Try
                ModNeoL.EnsureMigrationSwitchAtLoaded()
                RemoteConfig.LoadAsync(PathTemp).GetAwaiter().GetResult()
                NeoLFillServerConfig()
            Catch ex As Exception
                Logger.Warn(ex, "拉取远端配置失败")
            End Try
            RunInUi(
            Sub()
                If NeoLHasLauncherUpdate() Then
                    Dim LauncherCfg = RemoteConfig.Current.Launcher
                    Dim Text = $"发现新版本 {LauncherCfg.LatestVersion}（当前 {NeoLBuildVersion}）。" &
                        If(String.IsNullOrWhiteSpace(LauncherCfg.Changelog), "", $"{vbCrLf}{vbCrLf}{LauncherCfg.Changelog}") &
                        $"{vbCrLf}{vbCrLf}是否立即下载并更新？更新完成后启动器会自动重启。"
                    If MyMsgBox(Text, "启动器更新", "立即更新", "稍后再说") = 1 Then NeoLStartSelfUpdate()
                Else
                    Hint($"已是最新版本（{NeoLBuildVersion}）", HintType.Green)
                End If
            End Sub)
        End Sub, "NeoL Update Check")
    End Sub

    Private NeoLUpdateInProgress As Boolean = False
    Private NeoLPendingUpdateFile As String = Nothing '已下载并校验通过、待替换的新 exe 路径

    ''' <summary>
    ''' 启动器自更新：下载远端 config.json 的 launcher.downloadUrl 到临时文件，
    ''' sha256 校验（config 中为空则跳过校验并记日志），随后替换当前 exe 并重启；失败回滚。
    ''' </summary>
    Public Sub NeoLStartSelfUpdate()
        If NeoLUpdateInProgress Then
            Hint("启动器更新正在进行中……")
            Return
        End If
        NeoLUpdateInProgress = True
        RunInNewThread(
        Sub()
            Try
                Dim LauncherCfg = RemoteConfig.Current.Launcher
                If String.IsNullOrWhiteSpace(LauncherCfg.DownloadUrl) Then Throw New Exception("远端配置未提供启动器下载地址")
                Directory.CreateDirectory(PathTemp)
                Dim TempFile = PathTemp & "PCL-NeoL-update.exe"
                Logger.Info($"[NeoL更新] 开始下载启动器 {LauncherCfg.LatestVersion}：{LauncherCfg.DownloadUrl}")
                Hint($"正在下载启动器更新 {LauncherCfg.LatestVersion}……")
                '自家服务器直连不走代理（与远端配置 / 清单拉取一致）
                Using Client As New HttpClient(New HttpClientHandler With {.UseProxy = False}) With {.Timeout = TimeSpan.FromMinutes(10)}
                    Dim Bytes = Client.GetByteArrayAsync(LauncherCfg.DownloadUrl).GetAwaiter().GetResult()
                    File.WriteAllBytes(TempFile, Bytes)
                End Using
                If String.IsNullOrWhiteSpace(LauncherCfg.Sha256) Then
                    Logger.Warn("[NeoL更新] 远端配置未提供 sha256，跳过完整性校验")
                Else
                    Dim Actual As String
                    Using Sha = System.Security.Cryptography.SHA256.Create()
                        Using Fs = File.OpenRead(TempFile)
                            Actual = BitConverter.ToString(Sha.ComputeHash(Fs)).Replace("-", "").ToLowerInvariant()
                        End Using
                    End Using
                    If Actual <> LauncherCfg.Sha256.Trim.ToLowerInvariant() Then
                        Try
                            File.Delete(TempFile)
                        Catch
                        End Try
                        Throw New Exception($"下载文件校验失败（期望 {LauncherCfg.Sha256}，实际 {Actual}），已放弃更新")
                    End If
                    Logger.Info("[NeoL更新] sha256 校验通过")
                End If
                NeoLPendingUpdateFile = TempFile
                NeoLApplyUpdateAndRestart()
            Catch ex As Exception
                Logger.Error(ex, "启动器自更新失败", LogBehavior.Toast)
                RunInUi(Sub() MyMsgBox($"启动器更新失败：{ex.Message}{vbCrLf}当前版本未受影响，可稍后重试。", "启动器更新", IsWarn:=True))
            Finally
                NeoLUpdateInProgress = False
            End Try
        End Sub, "NeoL Self Update")
    End Sub

    ''' <summary>
    ''' 把已校验的新 exe 替换到当前 exe 位置并重启：旧 exe 改名临时文件（新版启动后清理，不生成 .bak），
    ''' 新 exe 就位后启动新进程并退出旧进程；替换失败回滚恢复旧 exe。
    ''' </summary>
    Private Sub NeoLApplyUpdateAndRestart()
        Dim NewFile = NeoLPendingUpdateFile
        If String.IsNullOrEmpty(NewFile) OrElse Not File.Exists(NewFile) Then Return
        Dim OldFile = PathExe
        Dim BakFile = OldFile & ".neolold"
        Dim Renamed = False
        Try
            If File.Exists(BakFile) Then File.Delete(BakFile)
            File.Move(OldFile, BakFile) '运行中的 exe 可以改名
            Renamed = True
            File.Copy(NewFile, OldFile)
            Logger.Info("[NeoL更新] 已替换启动器，正在重启（旧版临时文件由新版启动时清理）")
            Process.Start(OldFile)
        Catch ex As Exception
            '回滚：删掉可能不完整的新 exe，恢复旧 exe
            Try
                If Renamed Then
                    If File.Exists(OldFile) Then File.Delete(OldFile)
                    If File.Exists(BakFile) Then File.Move(BakFile, OldFile)
                End If
            Catch RollbackEx As Exception
                Logger.Error(RollbackEx, "启动器更新回滚失败")
            End Try
            Throw New Exception($"替换启动器失败，已恢复旧版本：{ex.Message}", ex)
        End Try
        NeoLPendingUpdateFile = Nothing
        IsUpdateWaitingRestart = False
        RunInUi(Sub() FormMain.EndProgramForce())
    End Sub

    Friend IsUpdateWaitingRestart As Boolean = False
    Public Sub UpdateRestart(TriggerRestartAndByEnd As Boolean)
        '关闭程序时若有已下载校验好的新版，在此替换并重启（NeoLStartSelfUpdate 通常已直接完成替换）
        If Not IsUpdateWaitingRestart Then Return
        IsUpdateWaitingRestart = False
        Try
            NeoLApplyUpdateAndRestart()
        Catch ex As Exception
            Logger.Error(ex, "启动器更新替换失败", LogBehavior.Toast)
        End Try
    End Sub

    ''' <summary>
    ''' --update 参数入口：等旧进程退出后把 NewFileName 替换到 OldFileName（不保留 .bak），
    ''' TriggerRestart 时启动新进程。替换失败回滚恢复旧文件。
    ''' </summary>
    Public Sub UpdateReplace(ProcessId As Integer, OldFileName As String, NewFileName As String, TriggerRestart As Boolean)
        Try
            Try
                Using OldProcess = Process.GetProcessById(ProcessId)
                    OldProcess.WaitForExit(30000)
                End Using
            Catch
                '旧进程已退出或不存在
            End Try
            Dim BakFile = OldFileName & ".neolold"
            If File.Exists(BakFile) Then File.Delete(BakFile)
            If File.Exists(OldFileName) Then File.Move(OldFileName, BakFile)
            Try
                File.Copy(NewFileName, OldFileName)
            Catch
                If Not File.Exists(OldFileName) AndAlso File.Exists(BakFile) Then File.Move(BakFile, OldFileName)
                Throw
            End Try
            Try
                If File.Exists(BakFile) Then File.Delete(BakFile)
            Catch
            End Try
            Logger.Info($"[NeoL更新] 已替换启动器文件：{OldFileName}")
            If TriggerRestart Then Process.Start(OldFileName)
        Catch ex As Exception
            Logger.Error(ex, "启动器更新替换失败")
            MsgBox($"启动器更新失败：{ex.Message}", MsgBoxStyle.Critical, "启动器更新")
        End Try
    End Sub

    ''' <summary>
    ''' 确保 PathTemp/Latest.exe 是最新正式版的 PCL，它会被用于整合包打包。
    ''' 如果不是，则下载一个。
    ''' </summary>
    Friend Sub DownloadLatestPCL(Optional LoaderToSyncProgress As LoaderBase = Nothing)
        '注意：如果要自行实现这个功能，请换用另一个文件路径，以免与官方版本冲突
    End Sub

#End Region

#Region "联网配置"

    ''' <summary>
    ''' 联网获取的配置信息。
    ''' 若获取失败或仍在获取中，可能为 Nothing。
    ''' </summary>
    Public ServerConfig As JObject

    Public ServerLoader As New LoaderTask(Of Integer, Integer)("PCL 配置更新", Sub() NeoLLoadRemoteConfig(), Priority:=ThreadPriority.BelowNormal) With
        {.ReloadTimeout = 1000 * 60 * 60} '超时 1 小时

    ''' <summary>
    ''' 拉取远端 config.json（公告 / 服务器地址 / 卡片顺序 / 清单 / 启动器版本），填充 ServerConfig；
    ''' 远端标记强制更新且确有新版时弹窗，只给更新选项。断网时 RemoteConfig 内部读缓存 / 用默认值，不抛异常。
    ''' </summary>
    Private Sub NeoLLoadRemoteConfig()
        '清理自更新留下的旧版临时文件与历史 .bak（不删用户其他文件）
        Try
            For Each Leftover In New String() {PathExe & ".neolold", PathExe & ".bak"}
                Try
                    If File.Exists(Leftover) Then File.Delete(Leftover)
                Catch
                End Try
            Next
        Catch
        End Try
        ModNeoL.EnsureMigrationSwitchAtLoaded()
        RemoteConfig.LoadAsync(PathTemp).GetAwaiter().GetResult()
        NeoLFillServerConfig()
        Logger.Info($"[NeoL远端配置] 公告「{RemoteConfig.Current.Announcement.Title}」，服务器 {RemoteConfig.Current.Server.Address}:{RemoteConfig.Current.Server.Port}，启动器最新 {RemoteConfig.Current.Launcher.LatestVersion}（本地 {NeoLBuildVersion}）")
        If RemoteConfig.Current.Launcher.ForceUpdate AndAlso NeoLHasLauncherUpdate() Then
            RunInUi(
            Sub()
                MyMsgBox($"启动器 {RemoteConfig.Current.Launcher.LatestVersion} 为强制更新（当前 {NeoLBuildVersion}），需要更新后才能继续使用。", "启动器更新", "立即更新", ForceWait:=True)
                NeoLStartSelfUpdate()
            End Sub)
        End If
    End Sub

    ''' <summary>
    ''' 把 RemoteConfig.Current 序列化填入 ServerConfig（键名与 config.json 一致），供既有代码读取。
    ''' </summary>
    Private Sub NeoLFillServerConfig()
        Try
            ServerConfig = JObject.Parse(JsonConvert.SerializeObject(RemoteConfig.Current))
        Catch ex As Exception
            Logger.Warn(ex, "填充 ServerConfig 失败")
        End Try
    End Sub

#End Region

#Region "赞助等级"

    Public ReadOnly Property CurrentRank As DonationRank
        Get
            Return DonationRank.None
        End Get
    End Property

    Public Sub InputPotatoCode(IsUpdating As Boolean)
    End Sub
    Friend Sub GeneratePotatoCode()
    End Sub

    ''' <summary>
    ''' 获取设备识别码。
    ''' </summary>
    Friend Function GetIdentify() As String
        Return "0000-0000-0000-0000"
    End Function

#End Region

End Module
