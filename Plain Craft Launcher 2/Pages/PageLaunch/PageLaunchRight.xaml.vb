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
        Finally
            IsInitializing = False
        End Try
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
        '老人默认折叠为一行（点击可展开并记住）；有清单更新/选择待同步/同步中强制展开
        Dim ForceExpand As Boolean = HasPackUpdate OrElse IsSyncing OrElse IsSelectionDirty
        Dim Collapsed As Boolean = Veteran AndAlso Not ForceExpand AndAlso
                                   Not Settings.Get(Of Boolean)("NeoLDownloadExpanded")
        PanDownloadFull.Visibility = (Not Collapsed).ToVisibility
        PanDownloadLine.Visibility = Collapsed.ToVisibility
        BtnDownloadCollapse.Visibility = (Veteran AndAlso Not Collapsed AndAlso Not ForceExpand).ToVisibility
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
        LabDownloadLineStatus.Text = DownloadLineText(LocalVersion)
        BtnDownload.IsEnabled = True
        BtnDownloadLine.IsEnabled = True
        UpdatePresetUi()
    End Sub


    ''' <summary>折叠行状态：版本 + 当前预设/分类组合，末尾 › 提示可点开。</summary>
    Private Function DownloadLineText(LocalVersion As String) As String
        Dim VersionText As String = If(String.IsNullOrWhiteSpace(LocalVersion), "", $" v{LocalVersion}")
        Dim PresetName As String = If(ModNeoLPack.IsCustom(), "自定义",
                                      If(ModNeoLPack.EffectivePreset() = ModNeoLPack.PresetFull, "完整版", "轻量版"))
        Dim Parts As New List(Of String) From {$"整合包{VersionText}", PresetName}
        If PackManifestCache IsNot Nothing Then
            For Each Group In New String() {"scenery", "building"}
                Dim Counts = ModNeoLPack.GroupCounts(PackManifestCache, Group)
                If Counts.Total > 0 Then
                    Parts.Add($"{ModNeoLPack.GroupName(Group)}{If(Counts.Selected = Counts.Total, "开", If(Counts.Selected = 0, "关", $"{Counts.Selected}/{Counts.Total}"))}")
                End If
            Next
            Dim Extra = ModNeoLPack.GroupCounts(PackManifestCache, "extra")
            If Extra.Total > 0 Then Parts.Add($"额外增强 {Extra.Selected}/{Extra.Total}")
        End If
        Return String.Join(" · ", Parts) & " 已就绪 ›"
    End Function

    Private Sub PanDownloadLine_Click(sender As Object, e As MouseButtonEventArgs) Handles PanDownloadLine.MouseLeftButtonUp
        Settings.Set("NeoLDownloadExpanded", True)
        UpdateDownloadCard()
    End Sub

    Private Sub BtnDownloadCollapse_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnDownloadCollapse.Click
        e.Handled = True
        Settings.Set("NeoLDownloadExpanded", False)
        UpdateDownloadCard()
    End Sub

    ''' <summary>拉清单供自定义选项渲染（失败不影响下载卡主体）。</summary>
    Private Async Sub LoadPackManifestAsync()
        Try
            Dim Manifest = Await New PackSync().FetchManifestAsync()
            If Manifest IsNot Nothing Then
                ModNeoLPack.MigrateCustomForNewContent(Manifest)
                PackManifestCache = Manifest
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

    ''' <summary>选择变化后：刷新预设显示与选项勾选，已装时提示需同步应用。</summary>
    Private Sub OnPackSelectionChanged()
        UpdatePresetUi()
        If PanPackOptions.Visibility = Visibility.Visible AndAlso PackManifestCache IsNot Nothing Then BuildPackOptions()
        If ModNeoL.IsVeteran() AndAlso Not IsSyncing Then
            IsSelectionDirty = True
            UpdateDownloadCard()
            Hint("选择已保存，点「应用更改并同步」增删模组", HintType.Blue)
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
            UpdateDownloadCard()
            RenderCardOrder()
        Catch ex As Exception
            Logger.Warn(ex, "检查整合包更新失败")
        End Try
    End Sub

    Private Async Sub BtnDownload_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnDownload.Click, BtnDownloadLine.Click
        e.Handled = True '折叠行上的按钮不触发整行展开
        If IsSyncing Then Return
        '已装、无已知更新、无待同步选择时，按钮是「检查更新」：先查，有更新才同步
        If ModNeoL.IsVeteran() AndAlso Not HasPackUpdate AndAlso Not IsSelectionDirty Then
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
                IsSelectionDirty = False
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
            Dim VerifyResult As InviteVerifyResult = Await New InviteClient().VerifyAsync(Code, GameName)
            If Not VerifyResult.Ok Then
                LabVoiceStatus.Text = VerifyResult.ErrorMessage
                Hint(VerifyResult.ErrorMessage, HintType.Red)
                If Not String.IsNullOrEmpty(Code) Then Hint("管理员码可能已失效，可在更多→森域长物页修改", HintType.Red)
                Return
            End If
            LabVoiceStatus.Text = $"身份已确认（{VerifyResult.Name}{If(VerifyResult.Admin, " · Root", "")}），正在连接语音频道……"
            ModNeoL.Voice.Connect(VerifyResult.MumbleHost, VerifyResult.MumblePort, VerifyResult.Name, "", VerifyResult.Admin)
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
