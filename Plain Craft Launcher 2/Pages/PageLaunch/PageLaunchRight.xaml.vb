Imports NeoLCore

''' <summary>
''' 主页右侧：森域长物四卡片（公告 / 服务器地址 / 语音 / 下载）。
''' 卡片顺序与组成由远端配置 cardsNew（新人）/ cardsVeteran（老人）决定，
''' 卡片类型本地实现，未知类型跳过；离线时 RemoteConfig 自动回退缓存/默认值。
''' </summary>
Public Class PageLaunchRight
    Implements IRefreshable

    Private IsInitializing As Boolean = False
    Private IsEventsInit As Boolean = False
    Private IsSyncing As Boolean = False
    Private IsVoiceBusy As Boolean = False
    Private HasPackUpdate As Boolean = False
    Private IsPackUpdateChecked As Boolean = False
    Private LatestPackVersion As String = ""

    Private Sub Init() Handles Me.Loaded
        PanBack.ScrollToHome()
        PanLog.Visibility = ModeDebug.ToVisibility
        '快照版提示
        PanHint.Visibility =
            (BuildType <> BuildTypes.Release AndAlso VersionBranchMain = "Official" AndAlso
             CurrentRank < DonationRank.Rank23 AndAlso Not Settings.Get(Of Boolean)("HintSnapshot")).ToVisibility
        InitEvents()
        '直达进服复选框状态（作用于左侧开始游戏按钮，见 ModNeoLInstall / 启动逻辑）
        IsInitializing = True
        Try
            CheckDirectJoin.Checked = Settings.Get(Of Boolean)("NeoLDirectJoin")
        Finally
            IsInitializing = False
        End Try
        '先用当前配置（默认值/缓存）渲染，再异步拉远端配置后刷新
        RenderAll()
        LoadRemoteConfigAsync()
        CheckPackUpdateAsync()
    End Sub

    Private Sub InitEvents()
        If IsEventsInit Then Return
        IsEventsInit = True
        AddHandler RemoteConfig.Updated, AddressOf OnRemoteConfigUpdated
        AddHandler ModNeoL.Voice.StatusChanged, AddressOf OnVoiceStatusChanged
        AddHandler ModNeoL.Voice.MembersChanged, AddressOf OnVoiceMembersChanged
        AddHandler ModNeoL.Voice.SpeakingChanged, AddressOf OnVoiceSpeakingChanged
    End Sub

    Private Async Sub LoadRemoteConfigAsync()
        Try
            Await ModNeoL.EnsureRemoteConfigAsync()
            RenderAll()
        Catch ex As Exception
            Logger.Warn(ex, "加载森域长物远端配置失败，主页继续使用缓存/默认配置")
        End Try
    End Sub

    Private Sub OnRemoteConfigUpdated(sender As Object, e As EventArgs)
        RunInUi(Sub() RenderAll())
    End Sub

    ''' <summary>
    ''' 立即强制刷新主页。必须在 UI 线程调用。
    ''' </summary>
    Public Sub ForceRefresh() Implements IRefreshable.Refresh
        Logger.Info("要求强制刷新主页")
        If FrmMain.PageCurrent.Page = FormMain.PageType.Launch Then
            PanBack.ScrollToHome()
            RenderAll()
            IsPackUpdateChecked = False
            CheckPackUpdateAsync()
        Else
            FrmMain.PageChange(FormMain.PageType.Launch)
        End If
    End Sub

#Region "卡片渲染"

    Private Sub RenderAll()
        UpdateBanner()
        UpdateAnnouncementCard()
        UpdateServerCard()
        UpdateVoiceCard()
        UpdateDownloadCard()
        RenderCardOrder()
    End Sub

    ''' <summary>
    ''' 按远端配置的卡片顺序重排四卡片；未知类型跳过，未列出的卡片隐藏。
    ''' 老人且整合包有更新时，下载卡提前到最前并展开。
    ''' </summary>
    Private Sub RenderCardOrder()
        Dim Config = RemoteConfig.Current
        Dim Veteran As Boolean = ModNeoL.IsVeteran()
        Dim Order As IEnumerable(Of String) = If(Veteran, Config.CardsVeteran, Config.CardsNew)
        If Order Is Nothing Then
            Order = If(Veteran,
                       New String() {"announcement", "server", "voice", "download"},
                       New String() {"download", "server", "voice", "announcement"})
        End If
        Dim CardMap As New Dictionary(Of String, MyCard) From {
            {"announcement", CardAnnouncement},
            {"server", CardServer},
            {"voice", CardVoice},
            {"download", CardDownload}
        }
        Dim Ordered As New List(Of MyCard)
        For Each CardType In Order
            If CardType Is Nothing Then Continue For
            Dim Card As MyCard = Nothing
            If CardMap.TryGetValue(CardType.Trim().ToLowerInvariant(), Card) AndAlso Not Ordered.Contains(Card) Then
                Ordered.Add(Card)
            End If
            '未知卡片类型直接跳过（远端新增类型时旧版启动器不崩）
        Next
        '老人有整合包更新：下载卡展开并提前到最前
        If Veteran AndAlso HasPackUpdate AndAlso Ordered.Contains(CardDownload) Then
            Ordered.Remove(CardDownload)
            Ordered.Insert(0, CardDownload)
        End If
        '公告为空时不显示公告卡，避免空白卡片
        Dim AnnouncementEmpty As Boolean = Config.Announcement Is Nothing OrElse
            (String.IsNullOrWhiteSpace(Config.Announcement.Title) AndAlso String.IsNullOrWhiteSpace(Config.Announcement.Text))
        PanCards.Children.Clear()
        For Each Card In Ordered
            Card.Visibility = If(Card Is CardAnnouncement AndAlso AnnouncementEmpty, Visibility.Collapsed, Visibility.Visible)
            PanCards.Children.Add(Card)
        Next
        For Each Card In CardMap.Values
            If Not Ordered.Contains(Card) Then Card.Visibility = Visibility.Collapsed
        Next
    End Sub

    Private Sub UpdateBanner()
        Dim HasUpdate As Boolean = False
        Try
            HasUpdate = NeoLHasLauncherUpdate()
        Catch ex As Exception
            Logger.Warn(ex, "检查启动器更新失败")
        End Try
        PanUpdateBanner.Visibility = HasUpdate.ToVisibility
        If HasUpdate Then
            Dim Latest As String = RemoteConfig.Current.Launcher?.LatestVersion
            LabUpdateBanner.Text = If(String.IsNullOrWhiteSpace(Latest),
                                      "森域长物修改版有新版本可用，建议更新后再启动游戏。",
                                      $"森域长物修改版 v{Latest} 已发布，建议更新后再启动游戏。")
        End If
    End Sub

    Private Sub BtnSelfUpdate_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnSelfUpdate.Click
        NeoLStartSelfUpdate()
    End Sub

    Private Sub UpdateAnnouncementCard()
        Dim Announcement = RemoteConfig.Current.Announcement
        If Announcement Is Nothing Then Return
        CardAnnouncement.Title = If(String.IsNullOrWhiteSpace(Announcement.Title), "公告", Announcement.Title)
        LabAnnouncementDate.Text = If(Announcement.[Date], "")
        LabAnnouncementDate.Visibility = (Not String.IsNullOrWhiteSpace(Announcement.[Date])).ToVisibility
        LabAnnouncementText.Text = If(Announcement.Text, "")
    End Sub

    Private Sub UpdateServerCard()
        Dim Server = RemoteConfig.Current.Server
        If Server Is Nothing Then Return
        LabServerName.Text = If(String.IsNullOrWhiteSpace(Server.Name), "森域长物", Server.Name)
        LabServerAddress.Text = ServerAddressText()
    End Sub

    Private Function ServerAddressText() As String
        Dim Server = RemoteConfig.Current.Server
        If Server Is Nothing OrElse String.IsNullOrWhiteSpace(Server.Address) Then Return "play.akihito.dpdns.org"
        If Server.Port > 0 AndAlso Server.Port <> 25565 Then Return $"{Server.Address}:{Server.Port}"
        Return Server.Address
    End Function

    Private Sub BtnCopyServer_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnCopyServer.Click
        ClipboardSet(ServerAddressText())
    End Sub

    Private Sub CheckDirectJoin_Change(sender As Object, user As Boolean) Handles CheckDirectJoin.Change
        If IsInitializing Then Return
        Settings.Set("NeoLDirectJoin", CheckDirectJoin.Checked)
    End Sub

#End Region

#Region "下载卡"

    Private Sub UpdateDownloadCard()
        Dim Veteran As Boolean = ModNeoL.IsVeteran()
        '老人无更新且未在同步时折叠为一行；有更新/同步中展开
        Dim Collapsed As Boolean = Veteran AndAlso Not HasPackUpdate AndAlso Not IsSyncing
        PanDownloadFull.Visibility = (Not Collapsed).ToVisibility
        PanDownloadLine.Visibility = Collapsed.ToVisibility
        If IsSyncing Then Return '同步中状态文字由进度回调维护
        Dim LocalVersion As String = ""
        Try
            LocalVersion = ModNeoLInstall.GetLocalPackVersion()
        Catch ex As Exception
            Logger.Warn(ex, "读取本地整合包版本失败")
        End Try
        Dim VersionText As String = If(String.IsNullOrWhiteSpace(LocalVersion), "", $"（v{LocalVersion}）")
        If Not Veteran Then
            LabDownloadStatus.Text = "尚未安装森域长物整合包，点一键下载即可装好游戏与优化模组。"
            BtnDownload.Text = "一键下载"
            BtnDownload.ColorType = MyButton.ColorState.Highlight
        ElseIf HasPackUpdate Then
            Dim LatestText As String = If(String.IsNullOrWhiteSpace(LatestPackVersion), "", $" v{LatestPackVersion}")
            LabDownloadStatus.Text = $"整合包有新版本{LatestText}（当前{VersionText}），建议更新后再进服。"
            BtnDownload.Text = "立即更新"
            BtnDownload.ColorType = MyButton.ColorState.Highlight
        Else
            LabDownloadStatus.Text = $"整合包已安装{VersionText}，可以开始游戏了。"
            LabDownloadLineStatus.Text = $"整合包已安装{VersionText}"
            BtnDownload.Text = "检查更新"
            BtnDownload.ColorType = MyButton.ColorState.Normal
        End If
        BtnDownload.IsEnabled = True
        BtnDownloadLine.IsEnabled = True
    End Sub

    Private Async Sub CheckPackUpdateAsync()
        If IsPackUpdateChecked Then Return
        IsPackUpdateChecked = True
        Try
            If Not ModNeoL.IsVeteran() Then Return
            Dim Info = Await ModNeoLInstall.CheckPackUpdateAsync()
            HasPackUpdate = Info IsNot Nothing AndAlso Info.HasUpdate
            LatestPackVersion = If(Info?.LatestVersion, "")
            UpdateDownloadCard()
            RenderCardOrder()
        Catch ex As Exception
            Logger.Warn(ex, "检查整合包更新失败")
        End Try
    End Sub

    Private Async Sub BtnDownload_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnDownload.Click, BtnDownloadLine.Click
        If IsSyncing Then Return
        '已装且无已知更新时，按钮是「检查更新」：先查，有更新才同步
        If ModNeoL.IsVeteran() AndAlso Not HasPackUpdate Then
            BtnDownload.IsEnabled = False
            BtnDownloadLine.IsEnabled = False
            LabDownloadStatus.Text = "正在检查整合包更新……"
            LabDownloadLineStatus.Text = "正在检查整合包更新……"
            Try
                Dim Info = Await ModNeoLInstall.CheckPackUpdateAsync()
                HasPackUpdate = Info IsNot Nothing AndAlso Info.HasUpdate
                LatestPackVersion = If(Info?.LatestVersion, "")
            Catch ex As Exception
                Logger.Warn(ex, "检查整合包更新失败")
                HasPackUpdate = False
            End Try
            UpdateDownloadCard()
            RenderCardOrder()
            If Not HasPackUpdate Then
                Hint("整合包已是最新版本", HintType.Green)
                Return
            End If
        End If
        SyncPackAsync()
    End Sub

    Private Async Sub SyncPackAsync()
        If IsSyncing Then Return
        IsSyncing = True
        UpdateDownloadCard() '展开下载卡
        BtnDownload.IsEnabled = False
        BtnDownloadLine.IsEnabled = False
        BtnDownload.Text = "下载中……"
        PanDownloadProgress.Visibility = Visibility.Visible
        SetDownloadProgress(-1)
        LabDownloadStatus.Text = "正在准备下载……"
        Try
            Dim Success As Boolean = Await ModNeoLInstall.SyncAllAsync(AddressOf OnSyncProgress)
            If Success Then
                HasPackUpdate = False
                Hint("森域长物整合包已就绪，可以开始游戏了", HintType.Green)
            Else
                Hint("整合包下载未完成，请检查网络后重试", HintType.Red)
            End If
        Catch ex As Exception
            Logger.Error(ex, "同步森域长物整合包失败", LogBehavior.Toast)
            LabDownloadStatus.Text = "下载失败：" & ex.Message
        Finally
            IsSyncing = False
            PanDownloadProgress.Visibility = Visibility.Collapsed
            UpdateDownloadCard()
            RenderCardOrder() '装好后切换为老人顺序
        End Try
    End Sub

    Private Sub OnSyncProgress(StatusText As String, Ratio As Double)
        RunInUi(Sub()
                    If Not String.IsNullOrWhiteSpace(StatusText) Then LabDownloadStatus.Text = StatusText
                    SetDownloadProgress(Ratio)
                End Sub)
    End Sub

    Private Sub SetDownloadProgress(Ratio As Double)
        'Ratio 为 -1 表示不确定进度，显示一半
        Dim Clamped As Double = If(Ratio < 0, 0.5, Math.Max(0, Math.Min(1, Ratio)))
        ColDownloadProgressA.Width = New GridLength(Clamped, GridUnitType.Star)
        ColDownloadProgressB.Width = New GridLength(Math.Max(0.0001, 1 - Clamped), GridUnitType.Star)
    End Sub

#End Region

#Region "语音卡"

    Private Sub UpdateVoiceCard()
        Dim State = ModNeoL.Voice.State
        Select Case State
            Case VoiceConnectionState.Disconnected
                BtnVoiceConnect.Text = "连接语音"
                BtnVoiceConnect.ColorType = MyButton.ColorState.Highlight
                If String.IsNullOrWhiteSpace(LabVoiceStatus.Text) OrElse LabVoiceStatus.Text = "未连接" Then
                    LabVoiceStatus.Text = "未连接"
                End If
            Case VoiceConnectionState.Connecting, VoiceConnectionState.Reconnecting
                BtnVoiceConnect.Text = "取消连接"
                BtnVoiceConnect.ColorType = MyButton.ColorState.Red
            Case VoiceConnectionState.Connected
                BtnVoiceConnect.Text = "断开语音"
                BtnVoiceConnect.ColorType = MyButton.ColorState.Red
        End Select
        '未填邀请码时显示输入框；已保存邀请码则直接用保存的连接
        Dim SavedCode As String = Settings.Get(Of String)("NeoLInviteCode")
        Dim NeedInput As Boolean = String.IsNullOrWhiteSpace(SavedCode) AndAlso State = VoiceConnectionState.Disconnected
        TextVoiceInviteCode.Visibility = NeedInput.ToVisibility
        If NeedInput AndAlso String.IsNullOrWhiteSpace(TextVoiceInviteCode.Text) AndAlso Not String.IsNullOrWhiteSpace(SavedCode) Then
            TextVoiceInviteCode.Text = SavedCode
        End If
        RenderVoiceMembers(ModNeoL.Voice.GetMembersSnapshot())
    End Sub

    Private Sub RenderVoiceMembers(Members As IReadOnlyList(Of VoiceMemberInfo))
        If ModNeoL.Voice.State <> VoiceConnectionState.Connected OrElse Members Is Nothing OrElse Members.Count = 0 Then
            LabVoiceMembers.Visibility = Visibility.Collapsed
            Return
        End If
        Dim SpeakingNames = Members.Where(Function(m) m.IsSpeaking).Select(Function(m) m.Name).ToList()
        LabVoiceMembers.Text = $"频道内 {Members.Count} 人" &
            If(SpeakingNames.Count > 0, $" · 正在说话：{String.Join("、", SpeakingNames)}", "")
        LabVoiceMembers.Visibility = Visibility.Visible
    End Sub

    Private Async Sub BtnVoiceConnect_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnVoiceConnect.Click
        If IsVoiceBusy Then Return
        '已连接或重连中则断开
        If ModNeoL.Voice.State <> VoiceConnectionState.Disconnected Then
            ModNeoL.Voice.Disconnect()
            LabVoiceStatus.Text = "未连接"
            UpdateVoiceCard()
            Return
        End If
        Dim Code As String = If(TextVoiceInviteCode.Visibility = Visibility.Visible AndAlso
                                Not String.IsNullOrWhiteSpace(TextVoiceInviteCode.Text),
                                TextVoiceInviteCode.Text.Trim(),
                                Settings.Get(Of String)("NeoLInviteCode"))
        If String.IsNullOrWhiteSpace(Code) Then
            TextVoiceInviteCode.Visibility = Visibility.Visible
            Hint("请输入邀请码后再连接语音", HintType.Red)
            Return
        End If
        Code = Code.Trim()
        Settings.Set("NeoLInviteCode", Code)
        IsVoiceBusy = True
        BtnVoiceConnect.IsEnabled = False
        LabVoiceStatus.Text = "正在验证邀请码……"
        Try
            Dim VerifyResult As InviteVerifyResult = Await New InviteClient().VerifyAsync(Code)
            If Not VerifyResult.Ok Then
                LabVoiceStatus.Text = VerifyResult.ErrorMessage
                Hint(VerifyResult.ErrorMessage, HintType.Red)
                '保存的邀请码可能已失效，露出输入框让用户改
                TextVoiceInviteCode.Text = Code
                TextVoiceInviteCode.Visibility = Visibility.Visible
                Return
            End If
            LabVoiceStatus.Text = $"身份已确认（{VerifyResult.Name}），正在连接语音频道……"
            ModNeoL.Voice.Connect(VerifyResult.MumbleHost, VerifyResult.MumblePort, VerifyResult.Name)
        Catch ex As Exception
            Logger.Warn(ex, "连接语音异常")
            LabVoiceStatus.Text = "语音连接异常：" & ex.Message
            Hint("语音连接异常：" & ex.Message, HintType.Red)
        Finally
            IsVoiceBusy = False
            BtnVoiceConnect.IsEnabled = True
            UpdateVoiceCard()
        End Try
    End Sub

    Private Sub OnVoiceStatusChanged(sender As Object, e As VoiceStatusEventArgs)
        RunInUi(Sub()
                    If Not String.IsNullOrWhiteSpace(e.Message) Then LabVoiceStatus.Text = e.Message
                    UpdateVoiceCard()
                End Sub)
    End Sub

    Private Sub OnVoiceMembersChanged(sender As Object, members As IReadOnlyList(Of VoiceMemberInfo))
        RunInUi(Sub() RenderVoiceMembers(members))
    End Sub

    Private Sub OnVoiceSpeakingChanged(sender As Object, e As VoiceSpeakingEventArgs)
        RunInUi(Sub() RenderVoiceMembers(ModNeoL.Voice.GetMembersSnapshot()))
    End Sub

#End Region

End Class
