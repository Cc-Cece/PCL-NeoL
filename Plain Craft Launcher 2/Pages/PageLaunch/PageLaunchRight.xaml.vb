Imports System.ComponentModel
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
    Private PackManifestCache As PackManifest = Nothing
    Private IsBuildingPackOptions As Boolean = False
    Private IsUpdatingPackMode As Boolean = False
    Private IsUpdatingDownloadSource As Boolean = False
    Private IsProbingServers As Boolean = False
    Private ProbingServerKey As String = ""
    Private ServerProbeGeneration As Integer = 0
    Private CurrentServerEntries As List(Of RemoteServerEntry) = Nothing
    Private CurrentServerListKey As String = ""
    Private CurrentServerBatch As ServerProbeBatch = Nothing
    Private ReadOnly ServerChoiceModels As New List(Of ServerRouteChoiceItem)
    Private IsUpdatingServerCombo As Boolean = False

    ''' <summary>选择已改但尚未同步（持久化，重启后仍提示应用）。</summary>
    Private Property IsSelectionDirty As Boolean
        Get
            Return Settings.Get(Of Boolean)("NeoLPackDirty")
        End Get
        Set(value As Boolean)
            Settings.Set("NeoLPackDirty", value)
        End Set
    End Property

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
            IsUpdatingDownloadSource = True
            Try
                ComboDownloadSource.SelectedIndex = CInt(ModNeoLPack.DownloadSource())
            Finally
                IsUpdatingDownloadSource = False
            End Try
        Finally
            IsInitializing = False
        End Try
        '森域长物固定游戏目录：只注册，不覆盖用户当前选中的其他整合包；
        '仅当左侧已完成实例加载、当前未选中任何实例且森域长物已装时，才自动切到森域长物。
        Try
            ModNeoLInstall.EnsureNeoLGameFolder()
            If (FrmLaunchLeft Is Nothing OrElse FrmLaunchLeft.IsLoadFinished) AndAlso
               McInstanceSelected Is Nothing AndAlso ModNeoLInstall.IsPackInstalled() Then
                ModNeoLInstall.SwitchToNeoLInstance()
            End If
        Catch ex As Exception
            Logger.Warn(ex, "确保森域长物固定游戏目录失败")
        End Try
        InitCardFolding()
        '先用当前配置（默认值/缓存）渲染，再异步拉远端配置后刷新
        RenderAll()
        LoadRemoteConfigAsync()
        LoadPackManifestAsync()
        CheckPackUpdateAsync()
    End Sub

    Private Sub InitEvents()
        If IsEventsInit Then Return
        IsEventsInit = True
        AddHandler RemoteConfig.Updated, AddressOf OnRemoteConfigUpdated
        AddHandler ModNeoL.Voice.StatusChanged, AddressOf OnVoiceStatusChanged
        AddHandler ModNeoL.Voice.MembersChanged, AddressOf OnVoiceMembersChanged
        AddHandler ModNeoL.Voice.SpeakingChanged, AddressOf OnVoiceSpeakingChanged
        AddHandler ModNeoLOverlay.VoiceUiSync, Sub() UpdateVoiceCard()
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
            RefreshServerProbeAsync(True)
            IsPackUpdateChecked = False
            CheckPackUpdateAsync()
        Else
            FrmMain.PageChange(FormMain.PageType.Launch)
        End If
    End Sub


#Region "卡片统一折叠"

    '五卡统一折叠（MyCard CanSwap，与更多页同一套组件与动画）：标题行名称+状态摘要+箭头，
    '每卡单独记住展开状态（-1 未设过），非手风琴互斥。
    '默认：新人下载展开、老人公告展开，其余折叠；强制更新/整合包新版对应卡自动展开，优先级最高。
    Private ReadOnly CardFoldKeys As New Dictionary(Of MyCard, String)
    Private IsApplyingCardFold As Boolean = False

    Private Sub InitCardFolding()
        CardFoldKeys(CardAnnouncement) = "NeoLCardFoldAnnouncement"
        CardFoldKeys(CardServer) = "NeoLCardFoldServer"
        CardFoldKeys(CardVoice) = "NeoLCardFoldVoice"
        CardFoldKeys(CardDownload) = "NeoLCardFoldDownload"
        CardFoldKeys(CardUpdate) = "NeoLCardFoldUpdate"
        For Each Card In CardFoldKeys.Keys
            Dim Captured As MyCard = Card
            AddHandler Captured.Swap, Sub(Sender, E) OnCardSwap(Captured)
        Next
        ApplyCardFoldStates()
    End Sub

    Private Function CardDefaultExpanded(Card As MyCard) As Boolean
        If ModNeoL.IsVeteran() Then Return Card Is CardAnnouncement
        Return Card Is CardDownload
    End Function

    Private Sub ApplyCardFoldStates()
        IsApplyingCardFold = True
        Try
            For Each Pair In CardFoldKeys
                Dim Saved As Integer = Settings.Get(Of Integer)(Pair.Value)
                Dim Expanded As Boolean = If(Saved < 0, CardDefaultExpanded(Pair.Key), Saved > 0)
                SetCardExpanded(Pair.Key, Expanded, animate:=False)
            Next
        Finally
            IsApplyingCardFold = False
        End Try
        UpdateCardTitles()
    End Sub

    Private Sub SetCardExpanded(Card As MyCard, Expanded As Boolean, animate As Boolean)
        If Card.IsSwapped = Not Expanded Then
            UpdateCardTitles()
            Return
        End If
        If animate Then
            Card.IsSwapped = Not Expanded
        Else
            Dim RawUseAnimation As Boolean = Card.UseAnimation
            Card.UseAnimation = False
            Card.IsSwapped = Not Expanded
            Card.TriggerForceResize()
            RunInUi(Sub() Card.UseAnimation = RawUseAnimation, True)
        End If
        UpdateCardTitles()
    End Sub

    ''' <summary>自动展开（强制更新/整合包新版）：优先级高于上次折叠状态，并记为展开。</summary>
    Private Sub AutoExpandCard(Card As MyCard)
        Dim Key As String = Nothing
        If CardFoldKeys.TryGetValue(Card, Key) Then Settings.Set(Key, 1)
        SetCardExpanded(Card, True, animate:=True)
    End Sub

    Private Sub OnCardSwap(Card As MyCard)
        If IsApplyingCardFold Then Return
        Dim Key As String = Nothing
        If CardFoldKeys.TryGetValue(Card, Key) Then
            Settings.Set(Key, If(Card.IsSwapped, 0, 1))
        End If
        UpdateCardTitles()
    End Sub

    ''' <summary>折叠时标题行显示状态摘要，展开时只显示名称。</summary>
    Private Sub UpdateCardTitles()
        Try
            Dim Announcement = RemoteConfig.Current.Announcement
            Dim AnnouncementTitle As String = If(Announcement Is Nothing OrElse
                String.IsNullOrWhiteSpace(Announcement.Title), "公告", Announcement.Title.Trim())
            CardAnnouncement.Title = If(CardAnnouncement.IsSwapped,
                If(AnnouncementTitle = "公告", "公告", $"公告 · {AnnouncementTitle}"), AnnouncementTitle)
            CardServer.Title = If(CardServer.IsSwapped,
                $"服务器地址 · {ServerSummaryText()} · 直达{If(CheckDirectJoin.Checked, "开", "关")}", "服务器地址")
            CardVoice.Title = If(CardVoice.IsSwapped, $"语音频道 · {VoiceSummaryText()}", "语音频道")
            CardDownload.Title = If(CardDownload.IsSwapped, $"下载 · {DownloadSummaryText()}", "下载")
            CardUpdate.Title = If(CardUpdate.IsSwapped, $"检查更新 · {UpdateSummaryText()}", "检查更新")
        Catch ex As Exception
            Logger.Warn(ex, "更新卡片折叠摘要失败")
        End Try
    End Sub

    Private Function VoiceSummaryText() As String
        Select Case ModNeoL.Voice.State
            Case VoiceConnectionState.Connected
                Dim Count As Integer = ModNeoL.Voice.GetMembersSnapshot().Count
                Return $"已连接 · 在线 {Count} 人"
            Case VoiceConnectionState.Connecting, VoiceConnectionState.Reconnecting
                Return "连接中"
            Case Else
                Return "未连接"
        End Select
    End Function

    Private Function DownloadSummaryText() As String
        Dim LocalVersion As String = ""
        Try
            LocalVersion = ModNeoLInstall.GetLocalPackVersion()
        Catch
        End Try
        If String.IsNullOrWhiteSpace(LocalVersion) Then Return "尚未安装"
        Dim PresetName As String = If(ModNeoLPack.IsCustom(), "自定义",
            If(ModNeoLPack.EffectivePreset() = ModNeoLPack.PresetFull, "完整版", "轻量版"))
        Dim State As String = If(IsSyncing, "同步中",
            If(HasPackUpdate, $"有新版 v{LatestPackVersion}",
            If(IsSelectionDirty, "选择待同步", "已就绪")))
        Return $"整合包 v{LocalVersion} · {PresetName} · {State}"
    End Function

    Private Function UpdateSummaryText() As String
        Try
            If NeoLHasLauncherUpdate() Then
                Dim Cfg = RemoteConfig.Current.Launcher
                Return $"当前 v{NeoLBuildVersion} · 新版 v{Cfg?.LatestVersion}" &
                       If(Cfg IsNot Nothing AndAlso Cfg.ForceUpdate, "（强制更新）", "")
            End If
        Catch
        End Try
        Return $"当前 v{NeoLBuildVersion} · 已是最新"
    End Function

#End Region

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
        RefreshUpdateCard()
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

    ''' <summary>检查更新小卡刷新：当前版本/已最新/有新版+说明，强制更新标红。</summary>
    Private Sub RefreshUpdateCard()
        Dim HasUpdate As Boolean = False
        Try
            HasUpdate = NeoLHasLauncherUpdate()
        Catch ex As Exception
            Logger.Warn(ex, "检查启动器更新失败")
        End Try
        Dim Cfg = RemoteConfig.Current.Launcher
        If HasUpdate Then
            Dim Force As Boolean = Cfg IsNot Nothing AndAlso Cfg.ForceUpdate
            LabUpdateStatus.Text = $"当前版本 v{NeoLBuildVersion}，新版本 v{Cfg.LatestVersion} 已发布" &
                                   If(Force, "（强制更新，不更新无法启动游戏）", "")
            LabUpdateStatus.Foreground = If(Force, New SolidColorBrush(Color.FromRgb(214, 48, 49)),
                                            CType(FindResource("ColorBrush1"), Brush))
            LabUpdateChangelog.Text = If(Cfg.Changelog, "")
            LabUpdateChangelog.Visibility = (Not String.IsNullOrWhiteSpace(Cfg.Changelog)).ToVisibility
            BtnCheckUpdate.Text = "立即更新"
            BtnCheckUpdate.ColorType = If(Force, MyButton.ColorState.Red, MyButton.ColorState.Highlight)
        Else
            LabUpdateStatus.Text = $"当前版本 v{NeoLBuildVersion}，已是最新版本"
            LabUpdateStatus.Foreground = CType(FindResource("ColorBrush1"), Brush)
            LabUpdateChangelog.Visibility = Visibility.Collapsed
            BtnCheckUpdate.Text = "检查更新"
            BtnCheckUpdate.ColorType = MyButton.ColorState.Highlight
        End If
        UpdateCardTitles()
        If HasUpdate AndAlso Cfg IsNot Nothing AndAlso Cfg.ForceUpdate Then AutoExpandCard(CardUpdate)
    End Sub

    Private Async Sub BtnCheckUpdate_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnCheckUpdate.Click
        If NeoLHasLauncherUpdate() Then
            NeoLStartSelfUpdate()
            Return
        End If
        BtnCheckUpdate.IsEnabled = False
        LabUpdateStatus.Text = $"当前版本 v{NeoLBuildVersion}，正在检查更新……"
        Try
            Await ModNeoL.EnsureRemoteConfigAsync(True)
        Catch ex As Exception
            Logger.Warn(ex, "检查更新拉取远端配置失败")
        Finally
            BtnCheckUpdate.IsEnabled = True
            UpdateBanner()
            RefreshUpdateCard()
        End Try
    End Sub

    Private Sub UpdateAnnouncementCard()
        Dim Announcement = RemoteConfig.Current.Announcement
        If Announcement Is Nothing Then Return
        LabAnnouncementDate.Text = If(Announcement.[Date], "")
        LabAnnouncementDate.Visibility = (Not String.IsNullOrWhiteSpace(Announcement.[Date])).ToVisibility
        LabAnnouncementText.Text = If(Announcement.Text, "")
        UpdateCardTitles()
    End Sub

    Private Sub UpdateServerCard()
        Dim Server = RemoteConfig.Current.Server
        LabServerName.Text = If(Server Is Nothing OrElse String.IsNullOrWhiteSpace(Server.Name), "森域长物", Server.Name)

        Dim Entries As List(Of RemoteServerEntry) = ModNeoLInstall.GetNeoLServerEntries()
        Dim ListKey As String = BuildServerListKey(Entries)
        If Not String.Equals(CurrentServerListKey, ListKey, StringComparison.OrdinalIgnoreCase) OrElse ComboServer.Items.Count = 0 Then
            CurrentServerEntries = Entries
            CurrentServerListKey = ListKey
            RebuildServerComboItems(Entries)
        End If

        '当前列表正在测速中时不回填旧缓存，等待本次测速结果刷新
        If IsProbingServers AndAlso String.Equals(ProbingServerKey, ListKey, StringComparison.OrdinalIgnoreCase) Then
            UpdateCardTitles()
            Return
        End If

        Dim Cached As ServerProbeBatch = ServerProbe.GetCachedBatch(Entries)
        If Cached IsNot Nothing Then
            CurrentServerBatch = Cached
            ApplyServerProbeUi(Cached)
            SetRefreshServerButtonState(False)
        Else
            CurrentServerBatch = Nothing
            SetServerPingPendingUi()
            RefreshServerProbeAsync(False)
        End If
        UpdateCardTitles()
    End Sub

    Private Function BuildServerListKey(Entries As IReadOnlyList(Of RemoteServerEntry)) As String
        If Entries Is Nothing OrElse Entries.Count = 0 Then Return ""
        Return String.Join(vbLf, Entries.Select(Function(E) $"{E.Address}|{E.Badge}|{E.AutoRoute}|{E.Type}|{E.Order}"))
    End Function

    ''' <summary>按线路列表重建下拉项：首项固定为「自动选择」，其后为各线路徽标+延迟（不展示地址）。</summary>
    Private Sub RebuildServerComboItems(Entries As IReadOnlyList(Of RemoteServerEntry))
        Dim Template As DataTemplate = CType(FindResource("ServerRouteItemTemplate"), DataTemplate)
        Dim SavedSelection As String = ModNeoLInstall.GetSavedServerSelection()
        Dim DefaultChosen As RemoteServerEntry = ServerProbe.ChooseBestEntry(Entries, Nothing)

        IsUpdatingServerCombo = True
        Try
            ComboServer.Items.Clear()
            ServerChoiceModels.Clear()

            Dim AutoModel As New ServerRouteChoiceItem(
                key:=ModNeoLInstall.ServerSelectionAuto,
                isAuto:=True,
                prefixText:="自动选择",
                badgeText:=If(DefaultChosen?.Badge, ""),
                latencyText:="测速中…",
                isReachable:=False)
            ServerChoiceModels.Add(AutoModel)
            ComboServer.Items.Add(New MyComboBoxItem With {
                .Content = AutoModel,
                .ContentTemplate = Template,
                .Tag = AutoModel.Key
            })

            Dim SelectedIdx As Integer = 0
            For i As Integer = 0 To Entries.Count - 1
                Dim Entry As RemoteServerEntry = Entries(i)
                Dim RouteModel As New ServerRouteChoiceItem(
                    key:=Entry.Address,
                    isAuto:=False,
                    prefixText:="",
                    badgeText:=Entry.Badge,
                    latencyText:="测速中…",
                    isReachable:=False)
                ServerChoiceModels.Add(RouteModel)
                ComboServer.Items.Add(New MyComboBoxItem With {
                    .Content = RouteModel,
                    .ContentTemplate = Template,
                    .Tag = RouteModel.Key
                })
                If Not String.IsNullOrEmpty(SavedSelection) AndAlso
                   String.Equals(Entry.Address, SavedSelection, StringComparison.OrdinalIgnoreCase) Then
                    SelectedIdx = i + 1
                End If
            Next

            ComboServer.SelectedIndex = SelectedIdx
        Finally
            IsUpdatingServerCombo = False
        End Try
    End Sub

    Private Async Sub RefreshServerProbeAsync(ForceRefresh As Boolean)
        Dim Entries As List(Of RemoteServerEntry) = If(CurrentServerEntries, ModNeoLInstall.GetNeoLServerEntries())
        Dim Key As String = BuildServerListKey(Entries)
        If Not ForceRefresh AndAlso IsProbingServers AndAlso
           String.Equals(ProbingServerKey, Key, StringComparison.OrdinalIgnoreCase) Then Return

        ServerProbeGeneration += 1
        Dim CapturedGen As Integer = ServerProbeGeneration
        IsProbingServers = True
        ProbingServerKey = Key
        SetRefreshServerButtonState(True)
        If ForceRefresh OrElse CurrentServerBatch Is Nothing Then SetServerPingPendingUi()

        Try
            Dim Batch As ServerProbeBatch = Await ModNeoLInstall.ProbeServersAsync(ForceRefresh)
            RunInUi(Sub()
                        If CapturedGen = ServerProbeGeneration AndAlso
                           String.Equals(CurrentServerListKey, Key, StringComparison.OrdinalIgnoreCase) Then
                            CurrentServerBatch = Batch
                            ApplyServerProbeUi(Batch)
                        End If
                    End Sub)
        Catch ex As Exception
            Logger.Warn(ex, "刷新主页服务器测速失败")
            RunInUi(Sub()
                        If CapturedGen = ServerProbeGeneration AndAlso
                           String.Equals(CurrentServerListKey, Key, StringComparison.OrdinalIgnoreCase) Then
                            CurrentServerBatch = Nothing
                            ApplyServerProbeUi(Nothing)
                        End If
                    End Sub)
        Finally
            RunInUi(Sub()
                        If CapturedGen = ServerProbeGeneration Then
                            IsProbingServers = False
                            SetRefreshServerButtonState(False)
                        End If
                    End Sub)
        End Try
    End Sub

    Private Sub SetRefreshServerButtonState(Probing As Boolean)
        BtnRefreshServer.IsEnabled = Not Probing
        BtnRefreshServer.Text = If(Probing, "测速中…", "刷新")
    End Sub

    Private Sub SetServerPingPendingUi()
        For Each Model In ServerChoiceModels
            Model.LatencyText = "测速中…"
            Model.IsReachable = False
        Next
        UpdateCardTitles()
    End Sub

    Private Sub ApplyServerProbeUi(Batch As ServerProbeBatch)
        If ServerChoiceModels.Count = 0 Then Return
        Dim Entries As List(Of RemoteServerEntry) = If(CurrentServerEntries, ModNeoLInstall.GetNeoLServerEntries())
        Dim Chosen As RemoteServerEntry = ServerProbe.ChooseBestEntry(Entries, Batch?.ResultsByAddress)

        '首项「自动选择」更新当前自动选中线路的徽标与延迟，不改变用户手动选择
        Dim AutoModel As ServerRouteChoiceItem = ServerChoiceModels(0)
        AutoModel.BadgeText = If(Chosen?.Badge, "")
        Dim ChosenResult As ServerProbeResult = If(Chosen IsNot Nothing, Batch?.GetResult(Chosen.Address), Nothing)
        ApplySinglePingModel(AutoModel, ChosenResult)

        '其余各具体线路仅更新各自延迟/不可达状态
        For i As Integer = 1 To ServerChoiceModels.Count - 1
            Dim RouteModel As ServerRouteChoiceItem = ServerChoiceModels(i)
            ApplySinglePingModel(RouteModel, Batch?.GetResult(RouteModel.Key))
        Next

        UpdateCardTitles()
    End Sub

    Private Sub ApplySinglePingModel(Model As ServerRouteChoiceItem, Result As ServerProbeResult)
        If Result IsNot Nothing AndAlso Result.Reachable Then
            Model.LatencyText = $"{Result.LatencyMs}ms"
            Model.IsReachable = True
        Else
            Model.LatencyText = "不可达"
            Model.IsReachable = False
        End If
    End Sub

    Private Function ServerSummaryText() As String
        Dim SelectedItem = TryCast(ComboServer.SelectedItem, MyComboBoxItem)
        Dim Model = TryCast(SelectedItem?.Content, ServerRouteChoiceItem)
        If Model Is Nothing Then Return "自动选择"
        If Model.IsAuto Then
            Return If(String.IsNullOrEmpty(Model.BadgeText),
                      $"自动 · {Model.LatencyText}",
                      $"自动 · {Model.BadgeText} {Model.LatencyText}")
        End If
        Return $"{Model.BadgeText} {Model.LatencyText}"
    End Function

    Private Sub ComboServer_SelectionChanged(sender As Object, e As SelectionChangedEventArgs) Handles ComboServer.SelectionChanged
        If IsUpdatingServerCombo OrElse IsInitializing Then Return
        Dim SelectedItem = TryCast(ComboServer.SelectedItem, MyComboBoxItem)
        If SelectedItem Is Nothing Then Return
        Dim Key As String = If(TryCast(SelectedItem.Tag, String), ModNeoLInstall.ServerSelectionAuto)
        ModNeoLInstall.SetSavedServerSelection(Key)
        UpdateCardTitles()
    End Sub

    Private Sub BtnRefreshServer_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnRefreshServer.Click
        e.Handled = True
        If IsProbingServers Then Return
        RefreshServerProbeAsync(True)
    End Sub

    Private Sub BtnCopyServer_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnCopyServer.Click
        e.Handled = True
        ClipboardSet(ModNeoLInstall.GetEffectiveServerAddress(CurrentServerBatch))
    End Sub

    Private Sub CheckDirectJoin_Change(sender As Object, user As Boolean) Handles CheckDirectJoin.Change
        If IsInitializing Then Return
        Settings.Set("NeoLDirectJoin", CheckDirectJoin.Checked)
        UpdateCardTitles()
    End Sub

#End Region

#Region "下载卡"

    ''' <summary>
    ''' 按已同步快照重算选择脏标记：
    ''' 清单未加载或尚未安装时不改现有脏标记；老用户无快照时，若已脏则保留脏标记待同步后建快照，未脏时按当前选择初始化并置干净（不误报）；
    ''' 有快照时比对当前已选集合与快照集合，一致自动消脏，不一致标脏。
    ''' </summary>
    Private Sub RefreshSelectionDirty()
        If PackManifestCache Is Nothing OrElse Not ModNeoL.IsVeteran() Then Return
        Dim CurrentIds As HashSet(Of String) = ModNeoLPack.GetSelectedIds(PackManifestCache)
        Dim SavedRaw As String = If(Settings.Get(Of String)("NeoLPackSyncedIds"), "").Trim()
        If SavedRaw = "" Then
            If IsSelectionDirty Then Return
            ModNeoLPack.SaveSyncedIdsSnapshot(CurrentIds)
            IsSelectionDirty = False
            Return
        End If
        Dim SyncedIds As HashSet(Of String) = ModNeoLPack.ParseIdSnapshot(SavedRaw)
        IsSelectionDirty = Not CurrentIds.SetEquals(SyncedIds)
    End Sub

    ''' <summary>供左侧启动页完成实例加载后刷新下载卡（更新切换按钮可见性）。</summary>
    Public Sub RefreshDownloadCard()
        UpdateDownloadCard()
    End Sub

    Private Sub UpdateDownloadCard()
        Dim Veteran As Boolean = ModNeoL.IsVeteran()
        Try
            LabGameFolder.Text = ModNeoLInstall.GetNeoLGameFolder()
        Catch ex As Exception
            Logger.Warn(ex, "读取森域长物安装位置失败")
        End Try
        Dim LeftReady As Boolean = FrmLaunchLeft Is Nothing OrElse FrmLaunchLeft.IsLoadFinished
        BtnSwitchToNeoL.Visibility = (Veteran AndAlso Not IsSyncing AndAlso LeftReady AndAlso Not ModNeoLInstall.IsNeoLInstanceSelected()).ToVisibility
        If IsSyncing Then
            UpdateCardTitles()
            Return '同步中状态文字由进度回调维护
        End If
        If PackManifestCache IsNot Nothing Then RefreshSelectionDirty()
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
        ElseIf IsSelectionDirty Then
            LabDownloadStatus.Text = $"选择已更改{VersionText}，点「应用更改并同步」按新选择增删模组。"
            BtnDownload.Text = "应用更改并同步"
            BtnDownload.ColorType = MyButton.ColorState.Highlight
        ElseIf HasPackUpdate Then
            Dim LatestText As String = If(String.IsNullOrWhiteSpace(LatestPackVersion), "", $" v{LatestPackVersion}")
            LabDownloadStatus.Text = $"整合包有新版本{LatestText}（当前{VersionText}），建议更新后再进服。"
            BtnDownload.Text = "立即更新"
            BtnDownload.ColorType = MyButton.ColorState.Highlight
        Else
            LabDownloadStatus.Text = $"整合包已安装{VersionText}，可以开始游戏了。"
            BtnDownload.Text = "检查更新"
            BtnDownload.ColorType = MyButton.ColorState.Normal
        End If
        BtnDownload.IsEnabled = True
        UpdatePresetUi()
        UpdateCardTitles()
    End Sub


    Private Sub BtnSwitchToNeoL_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnSwitchToNeoL.Click
        e.Handled = True
        ModNeoLInstall.SwitchToNeoLInstance()
        UpdateDownloadCard()
        Hint("已切换到森域长物", HintType.Green)
    End Sub

    ''' <summary>更改固定安装位置：选文件夹后记住并切换注册，旧目录保留不删，需重新同步到新位置。</summary>
    Private Sub BtnChangeGameFolder_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnChangeGameFolder.Click
        e.Handled = True
        Try
            Dim Selected As String = Dialogs.SelectFolder("选择森域长物安装位置（将在其下建 .minecraft 游戏目录）", False).FirstOrDefault()
            If String.IsNullOrWhiteSpace(Selected) Then Return
            ModNeoLInstall.SetNeoLGameFolder(Selected)
            IsSelectionDirty = False
            ModNeoLPack.ClearSyncedIdsSnapshot()
            UpdateDownloadCard()
            RenderCardOrder()
            Hint($"安装位置已更改为 {ModNeoLInstall.GetNeoLGameFolder()}，点一键下载同步到新位置（旧目录保留未删）", HintType.Blue)
        Catch ex As Exception
            Logger.Warn(ex, "更改森域长物安装位置失败")
            Hint("更改安装位置失败：" & ex.Message, HintType.Red)
        End Try
    End Sub

    ''' <summary>拉清单供自定义选项渲染（失败不影响下载卡主体）。</summary>
    Private Async Sub LoadPackManifestAsync()
        Try
            ModNeoL.EnsureMigrationSwitchAtLoaded()
            Dim Manifest = Await New PackSync().FetchManifestAsync()
            If Manifest IsNot Nothing Then
                ModNeoLPack.MigrateCustomForNewContent(Manifest)
                PackManifestCache = Manifest
                RefreshSelectionDirty()
                UpdateDownloadCard()
                If ModNeoLPack.IsCustom() Then ShowPackOptions()
            End If
        Catch ex As Exception
            Logger.Warn(ex, "拉取整合包清单渲染自定义选项失败")
        End Try
    End Sub

    ''' <summary>下拉选择框：完整版/轻量版/自定义；推荐标记随本机配置，手动改过记住选择。</summary>
    Private Sub UpdatePresetUi()
        Dim Preset As String = ModNeoLPack.EffectivePreset()
        Dim Recommended As String = ModNeoLPack.AutoPreset()
        Dim Custom As Boolean = ModNeoLPack.IsCustom()
        Dim SizeSuffix As String = If(PackManifestCache Is Nothing, "",
                                      $" · 约 {ModNeoLPack.SizeText(ModNeoLPack.SelectedSize(PackManifestCache))}")
        Dim ChangedGroups As Integer = ModNeoLPack.CustomChangedGroupCount(PackManifestCache)

        IsUpdatingPackMode = True
        Try
            ItemModeFull.Content = "完整版" & If(Recommended = ModNeoLPack.PresetFull, "（推荐）", "") &
                If(Not Custom AndAlso Preset = ModNeoLPack.PresetFull, SizeSuffix, " · 适合 16GB 内存以上")
            ItemModeLite.Content = "轻量版" & If(Recommended = ModNeoLPack.PresetLite, "（推荐）", "") &
                If(Not Custom AndAlso Preset = ModNeoLPack.PresetLite, SizeSuffix, " · 适合低配")
            ItemModeCustom.Content = If(Custom,
                $"自定义选项 · 已改 {ChangedGroups} 组{SizeSuffix}",
                "自定义选项 · 展开分类逐个勾")
            ComboPackMode.SelectedIndex = If(Custom, 2, If(Preset = ModNeoLPack.PresetFull, 0, 1))
        Finally
            IsUpdatingPackMode = False
        End Try

        BtnRestorePreset.Visibility = Custom.ToVisibility
        Dim SizeText As String = If(PackManifestCache Is Nothing, "体积待清单加载",
                                    $"约 {ModNeoLPack.SizeText(ModNeoLPack.SelectedSize(PackManifestCache))}")
        LabPackPreset.Text = If(Custom,
            $"{SizeText} · 分类开关改动保留，切回预设可随时恢复",
            If(Preset = ModNeoLPack.PresetFull,
               $"{SizeText} · 含风景沉浸、建筑生电与装饰分类",
               $"{SizeText} · 只装核心优化、功能与语音"))
        If Not Custom Then PanPackOptions.Visibility = Visibility.Collapsed
    End Sub

    Private Sub ComboPackMode_SelectionChanged(sender As Object, e As SelectionChangedEventArgs) Handles ComboPackMode.SelectionChanged
        If IsUpdatingPackMode OrElse IsInitializing Then Return
        Select Case ComboPackMode.SelectedIndex
            Case 0
                ModNeoLPack.SetPreset(ModNeoLPack.PresetFull)
            Case 1
                ModNeoLPack.SetPreset(ModNeoLPack.PresetLite)
            Case 2
                ModNeoLPack.SetCustomMode(PackManifestCache)
                ShowPackOptions()
            Case Else
                Return
        End Select
        OnPackSelectionChanged()
    End Sub


    ''' <summary>下载源下拉：自动推荐测速选最快；手动选记住、不被测速覆盖，失败仍自动切其他源。</summary>
    Private Sub ComboDownloadSource_SelectionChanged(sender As Object, e As SelectionChangedEventArgs) Handles ComboDownloadSource.SelectionChanged
        If IsUpdatingDownloadSource OrElse IsInitializing Then Return
        Dim Source As PackDownloadSource = CType(Math.Max(0, Math.Min(3, ComboDownloadSource.SelectedIndex)), PackDownloadSource)
        ModNeoLPack.SetDownloadSource(Source)
        Hint(If(Source = PackDownloadSource.Auto,
                "下载源已设为自动推荐，同步时测速选最快",
                $"下载源已设为{PackDownloadSources.DisplayName(PackDownloadSources.KindOf(Source))}，失败自动切换其他源"),
             HintType.Blue)
    End Sub

    Private Sub BtnRestorePreset_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnRestorePreset.Click
        ModNeoLPack.RestorePreset()
        OnPackSelectionChanged()
    End Sub

    ''' <summary>自定义模式下展开分类开关区（清单未到先显示加载中）。</summary>
    Private Sub ShowPackOptions()
        PanPackOptions.Visibility = Visibility.Visible
        If PackManifestCache Is Nothing Then
            PanPackOptions.Children.Clear()
            PanPackOptions.Children.Add(New TextBlock With {
                .Text = "正在获取模组清单……", .Margin = New Thickness(0, 6, 0, 0)})
            LoadPackManifestAsync()
        Else
            BuildPackOptions()
        End If
    End Sub

    ''' <summary>选择变化后：刷新预设显示与选项勾选，已装时比对快照更新脏标记（一致自动消脏）。</summary>
    Private Sub OnPackSelectionChanged()
        UpdatePresetUi()
        If PanPackOptions.Visibility = Visibility.Visible AndAlso PackManifestCache IsNot Nothing Then BuildPackOptions()
        If ModNeoL.IsVeteran() AndAlso Not IsSyncing Then
            If PackManifestCache IsNot Nothing Then
                RefreshSelectionDirty()
            Else
                IsSelectionDirty = True
            End If
            UpdateDownloadCard()
            If IsSelectionDirty Then Hint("选择已保存，点「应用更改并同步」增删模组", HintType.Blue)
        End If
    End Sub

    Private Sub BuildPackOptions()
        If PackManifestCache Is Nothing OrElse IsBuildingPackOptions Then Return
        IsBuildingPackOptions = True
        Try
            PanPackOptions.Children.Clear()
            '一级分区（模组/光影包/资源包）-> 二级分类整组开关 -> 三级逐个勾选
            For Each Section In ModNeoLPack.Sections
                Dim SectionEntries = PackManifestCache.Files.Where(
                    Function(F) F IsNot Nothing AndAlso Section.Groups.Contains(If(F.Group, "").ToLowerInvariant())).ToList()
                If SectionEntries.Count = 0 Then Continue For
                Dim SectionSize As Long = SectionEntries.Where(Function(F) ModNeoLPack.IsSelected(F)).Sum(Function(F) F.Size)
                PanPackOptions.Children.Add(New TextBlock With {
                    .Text = $"{Section.Name}（已选 {ModNeoLPack.SizeText(SectionSize)}）",
                    .FontSize = 13, .FontWeight = FontWeights.Bold, .Margin = New Thickness(0, 12, 0, 0)})
                For Each Group In Section.Groups
                    Dim Entries = PackManifestCache.Files.Where(
                        Function(F) F IsNot Nothing AndAlso String.Equals(F.Group, Group, StringComparison.OrdinalIgnoreCase)).ToList()
                    If Entries.Count = 0 Then Continue For
                    Dim GroupSize As Long = Entries.Sum(Function(F) F.Size)
                    Dim AllOn As Boolean = Entries.All(Function(F) ModNeoLPack.IsSelected(F))
                    Dim GroupCheck As New MyCheckBox With {
                        .Text = $"{ModNeoLPack.GroupName(Group)}（整组，{ModNeoLPack.SizeText(GroupSize)}）",
                        .Checked = AllOn, .Height = 26, .Margin = New Thickness(12, 6, 0, 2)}
                    Dim CapturedGroup As String = Group
                    AddHandler GroupCheck.Change,
                        Sub(Sender, User)
                            If Not User OrElse IsBuildingPackOptions Then Return
                            ModNeoLPack.SetGroupSelected(PackManifestCache, CapturedGroup, GroupCheck.Checked)
                            OnPackSelectionChanged()
                        End Sub
                    PanPackOptions.Children.Add(GroupCheck)
                    For Each Entry In Entries
                        Dim Note As String = If(String.IsNullOrWhiteSpace(Entry.Note), "", $"，{Entry.Note}")
                        Dim Check As New MyCheckBox With {
                            .Text = $"{Entry.Name}（{ModNeoLPack.SizeText(Entry.Size)}{Note}）",
                            .Checked = ModNeoLPack.IsSelected(Entry), .Height = 24,
                            .Margin = New Thickness(36, 0, 0, 0)}
                        Dim CapturedId As String = Entry.Id
                        AddHandler Check.Change,
                            Sub(Sender, User)
                                If Not User OrElse IsBuildingPackOptions Then Return
                                ModNeoLPack.SetModSelected(PackManifestCache, CapturedId, Check.Checked)
                                OnPackSelectionChanged()
                            End Sub
                        PanPackOptions.Children.Add(Check)
                    Next
                Next
            Next
            PanPackOptions.Children.Add(New TextBlock With {
                .Text = "配置预置（配置预置分区）自动跟随对应模组，无需开关。核心模组定死不可关；完整版首次同步按显卡分档默认启用光影（检测不到显卡不启用），资源包默认启用，之后改动听你的。改动点「应用更改并同步」后增量增删，自加文件不受影响。",
                .FontSize = 11, .TextWrapping = TextWrapping.Wrap, .Margin = New Thickness(0, 10, 0, 0)})
        Finally
            IsBuildingPackOptions = False
        End Try
    End Sub

    Private Async Sub CheckPackUpdateAsync()
        If IsPackUpdateChecked Then Return
        IsPackUpdateChecked = True
        Try
            If Not ModNeoL.IsVeteran() Then Return
            Dim Info = Await ModNeoLInstall.CheckPackUpdateAsync()
            HasPackUpdate = Info IsNot Nothing AndAlso Info.HasUpdate
            LatestPackVersion = If(Info?.LatestVersion, "")
            If HasPackUpdate Then AutoExpandCard(CardDownload)
            UpdateDownloadCard()
            RenderCardOrder()
        Catch ex As Exception
            Logger.Warn(ex, "检查整合包更新失败")
        End Try
    End Sub

    Private Async Sub BtnDownload_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnDownload.Click
        e.Handled = True '折叠行上的按钮不触发整行展开
        If IsSyncing Then Return
        '已装、无已知更新、无待同步选择时，按钮是「检查更新」：先查，有更新才同步
        If ModNeoL.IsVeteran() AndAlso Not HasPackUpdate AndAlso Not IsSelectionDirty Then
            BtnDownload.IsEnabled = False
            LabDownloadStatus.Text = "正在检查整合包更新……"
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
        AutoExpandCard(CardDownload)
        UpdateDownloadCard()
        BtnDownload.IsEnabled = False
        BtnDownload.Text = "下载中……"
        PanDownloadProgress.Visibility = Visibility.Visible
        SetDownloadProgress(-1)
        LabDownloadStatus.Text = "正在准备下载……"
        Try
            Dim Success As Boolean = Await ModNeoLInstall.SyncAllAsync(AddressOf OnSyncProgress)
            If Success Then
                HasPackUpdate = False
                IsSelectionDirty = False
                If ModNeoLInstall.LastSyncedManifest IsNot Nothing Then
                    PackManifestCache = ModNeoLInstall.LastSyncedManifest
                    If PanPackOptions.Visibility = Visibility.Visible Then BuildPackOptions()
                End If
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
        RenderVoiceMembers(ModNeoL.Voice.GetMembersSnapshot())
        UpdateCardTitles()
    End Sub

    Private Sub RenderVoiceMembers(Members As IReadOnlyList(Of VoiceMemberInfo))
        If ModNeoL.Voice.State <> VoiceConnectionState.Connected OrElse Members Is Nothing OrElse Members.Count = 0 Then
            LabVoiceMembers.Visibility = Visibility.Collapsed
            Return
        End If
        Dim SpeakingNames = Members.Where(Function(m) m.IsSpeaking).Select(Function(m) m.Name & If(m.IsAdmin, " · Root", "")).ToList()
        LabVoiceMembers.Text = $"频道内 {Members.Count} 人" &
            If(ModNeoL.Voice.TransmitMode = VoiceTransmitMode.PushToTalk,
               $" · 按键说话 {ModNeoLOverlay.PttKeyName}", " · 自由麦") &
            If(ModNeoL.Voice.IsMuted, " · 已静音", "") &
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
        '免码直连：管理员码可选填，名字取当前游戏账号名
        '管理员码在更多→森域长物页填写并记住，主页连接自动带上
        Dim Code As String = If(Settings.Get(Of String)("NeoLInviteCode"), "").Trim()
        Dim GameName As String = McLoginName()
        If String.IsNullOrWhiteSpace(GameName) AndAlso String.IsNullOrEmpty(Code) Then
            Hint("请先在启动页设置游戏账号名", HintType.Red)
            Return
        End If
        Settings.Set("NeoLInviteCode", Code)
        IsVoiceBusy = True
        BtnVoiceConnect.IsEnabled = False
        LabVoiceStatus.Text = If(String.IsNullOrEmpty(Code), "正在连接语音……", "正在验证管理员码……")
        Try
            ModNeoL.EnsureMigrationSwitchAtLoaded()
            Dim VerifyResult As InviteVerifyResult = Await New InviteClient().VerifyAsync(Code, GameName)
            If Not VerifyResult.Ok Then
                LabVoiceStatus.Text = VerifyResult.ErrorMessage
                Hint(VerifyResult.ErrorMessage, HintType.Red)
                If Not String.IsNullOrEmpty(Code) Then Hint("管理员码可能已失效，可在更多→森域长物页修改", HintType.Red)
                Return
            End If
            LabVoiceStatus.Text = $"身份已确认（{VerifyResult.Name}{If(VerifyResult.Admin, " · Root", "")}），正在连接语音频道……"
            ModNeoL.Voice.Connect(VerifyResult.MumbleHost, VerifyResult.MumblePort, VerifyResult.Name, "", VerifyResult.Admin, VerifyResult.MumbleFallbackHost, VerifyResult.MumbleFallbackPort)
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

''' <summary>服务器线路下拉框数据项（供 DataTemplate 绑定，支持测速完成后原位刷新而不关闭下拉）。</summary>
Public Class ServerRouteChoiceItem
    Implements INotifyPropertyChanged

    Public Event PropertyChanged As PropertyChangedEventHandler Implements INotifyPropertyChanged.PropertyChanged

    Public ReadOnly Property Key As String
    Public ReadOnly Property IsAuto As Boolean

    Private _PrefixText As String = ""
    Public Property PrefixText As String
        Get
            Return _PrefixText
        End Get
        Set(value As String)
            Dim NextVal As String = If(value, "")
            If _PrefixText = NextVal Then Return
            _PrefixText = NextVal
            OnPropertyChanged(NameOf(PrefixText))
            OnPropertyChanged(NameOf(PrefixVisibility))
        End Set
    End Property

    Public ReadOnly Property PrefixVisibility As Visibility
        Get
            Return If(String.IsNullOrEmpty(_PrefixText), Visibility.Collapsed, Visibility.Visible)
        End Get
    End Property

    Private _BadgeText As String = ""
    Public Property BadgeText As String
        Get
            Return _BadgeText
        End Get
        Set(value As String)
            Dim NextVal As String = If(value, "")
            If _BadgeText = NextVal Then Return
            _BadgeText = NextVal
            OnPropertyChanged(NameOf(BadgeText))
            OnPropertyChanged(NameOf(BadgeVisibility))
        End Set
    End Property

    Public ReadOnly Property BadgeVisibility As Visibility
        Get
            Return If(String.IsNullOrEmpty(_BadgeText), Visibility.Collapsed, Visibility.Visible)
        End Get
    End Property

    Private _LatencyText As String = ""
    Public Property LatencyText As String
        Get
            Return _LatencyText
        End Get
        Set(value As String)
            Dim NextVal As String = If(value, "")
            If _LatencyText = NextVal Then Return
            _LatencyText = NextVal
            OnPropertyChanged(NameOf(LatencyText))
        End Set
    End Property

    Private _IsReachable As Boolean = False
    Public Property IsReachable As Boolean
        Get
            Return _IsReachable
        End Get
        Set(value As Boolean)
            If _IsReachable = value Then Return
            _IsReachable = value
            OnPropertyChanged(NameOf(IsReachable))
        End Set
    End Property

    Public Sub New(key As String, isAuto As Boolean, prefixText As String, badgeText As String, latencyText As String, isReachable As Boolean)
        Me.Key = If(key, "")
        Me.IsAuto = isAuto
        _PrefixText = If(prefixText, "")
        _BadgeText = If(badgeText, "")
        _LatencyText = If(latencyText, "")
        _IsReachable = isReachable
    End Sub

    Private Sub OnPropertyChanged(propertyName As String)
        RaiseEvent PropertyChanged(Me, New PropertyChangedEventArgs(propertyName))
    End Sub

    Public Overrides Function ToString() As String
        If IsAuto Then
            Return If(String.IsNullOrEmpty(_BadgeText),
                      $"自动选择 {_LatencyText}",
                      $"自动选择 [{_BadgeText}] {_LatencyText}")
        End If
        Return $"{_BadgeText} {_LatencyText}"
    End Function

End Class
