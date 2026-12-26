''' <summary>
''' 森域长物整合包一键安装与更新检测。
''' 同步 = 调用 PCL 内部合并安装（McInstallLoadersGet）装 Minecraft + Fabric 建「森域长物」实例，
''' 再用 PackSync 把清单模组同步进该实例，预置服务器条目，准备 Java，最后设为选中版本。
''' </summary>
Public Module ModNeoLInstall

    Public Const NeoLInstanceName As String = "森域长物"
    Private Const DefaultMinecraftVersion As String = "26.3"
    Private Const DefaultFabricVersion As String = "0.20.1"
    Private Const DefaultServerName As String = "森域长物 · CSUFTMC"
    Private Const DefaultServerAddress As String = "play.akihito.dpdns.org"
    Private Const DefaultServerPort As Integer = 25565
    Private Const DefaultServerV6Name As String = "森域长物 · IPv6 直连"
    Private Const DefaultServerV6Address As String = ServerProbe.DefaultV6Address

    Private ReadOnly SyncSemaphore As New SemaphoreSlim(1, 1)
    ''' <summary>最近一次同步成功使用的清单，供主页同步完成后刷新本地缓存，避免新旧清单比对误报脏。</summary>
    Public LastSyncedManifest As PackManifest = Nothing

    Public Class PackUpdateInfo
        Public HasUpdate As Boolean = False
        Public LatestVersion As String = ""
        Public Force As Boolean = False
    End Class

#Region "基础信息"

    ''' <summary>
    ''' 森域长物固定游戏目录（独立完整 .minecraft 根目录，以 \ 结尾）。
    ''' 首次选定后记入启动器配置（注册表），exe 从任何位置打开都指向同一目录；
    ''' 默认非系统盘（如 D:\森域长物\.minecraft），无 D 盘按剩余空间选其他非系统固定盘，
    ''' 只有系统盘才退回用户目录。旧位置（exe 同目录 .minecraft）数据直接忽略、不删除。
    ''' </summary>
    Public Function GetNeoLGameFolder() As String
        Dim Saved As String = Settings.Get(Of String)("NeoLGameFolder")
        If Not String.IsNullOrWhiteSpace(Saved) Then
            Dim Normalized As String = PathUtils.AddSlashSuffix(PathUtils.ForCompare(Saved.Trim()))
            Try
                Dim Root As String = Path.GetPathRoot(Normalized)
                If Root <> "" AndAlso Directory.Exists(Root) Then Return Normalized
            Catch ex As Exception
                Logger.Warn(ex, "已保存的森域长物游戏目录不可用，重新选择")
            End Try
        End If
        Dim Chosen As String = ChooseDefaultGameFolder()
        Settings.Set("NeoLGameFolder", Chosen)
        Logger.Info($"森域长物固定游戏目录选定：{Chosen}")
        Return Chosen
    End Function

    Private Function ChooseDefaultGameFolder() As String
        Try
            Dim SystemRoot As String = Path.GetPathRoot(Environment.SystemDirectory)
            Dim Candidates As New List(Of DriveInfo)
            For Each Drive In DriveInfo.GetDrives()
                Try
                    If Drive.DriveType = DriveType.Fixed AndAlso Drive.IsReady AndAlso
                       Not String.Equals(Drive.RootDirectory.FullName, SystemRoot, StringComparison.OrdinalIgnoreCase) Then
                        Candidates.Add(Drive)
                    End If
                Catch
                End Try
            Next
            Dim Preferred = Candidates.FirstOrDefault(
                Function(D) String.Equals(D.RootDirectory.FullName, "D:\", StringComparison.OrdinalIgnoreCase))
            If Preferred Is Nothing Then
                Preferred = Candidates.OrderByDescending(Function(D) D.AvailableFreeSpace).FirstOrDefault()
            End If
            If Preferred IsNot Nothing Then
                Return Preferred.RootDirectory.FullName & "森域长物\.minecraft\"
            End If
        Catch ex As Exception
            Logger.Warn(ex, "选择非系统盘失败，森域长物目录退回用户目录")
        End Try
        Return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) & "\森域长物\.minecraft\"
    End Function

    ''' <summary>手动更改固定游戏目录（下载卡「更改位置」）：记住新位置并注册切换；旧目录保留不删。</summary>
    Public Sub SetNeoLGameFolder(Folder As String)
        Dim Normalized As String = PathUtils.AddSlashSuffix(PathUtils.ForCompare(Folder.Trim()))
        '用户选的若不是 .minecraft 结尾，在其下建 .minecraft 作为根目录
        If Not Normalized.TrimEnd("\"c).EndsWith(".minecraft", StringComparison.OrdinalIgnoreCase) Then
            Normalized &= ".minecraft\"
        End If
        Settings.Set("NeoLGameFolder", Normalized)
        Logger.Info($"森域长物固定游戏目录更改为：{Normalized}")
        EnsureNeoLGameFolder(SelectFolder:=True)
    End Sub

    ''' <summary>
    ''' 确保固定目录就绪：建目录、注册为 PCL 游戏目录（LaunchFolders 名称「森域长物」）、加入 McFolderList。
    ''' 默认只注册，不切换当前选中的文件夹/版本；传入 SelectFolder:=True 时才切换到森域长物。
    ''' </summary>
    Public Function EnsureNeoLGameFolder(Optional SelectFolder As Boolean = False) As String
        Dim Folder As String = GetNeoLGameFolder()
        Try
            DirectoryUtils.Create(Folder & "versions\")
            McFolderLauncherProfilesJsonCreate(Folder)
            '注册到 PCL 游戏目录列表（名称>路径|...），已有同路径则不重复
            Dim Entries As New List(Of String)(
                Settings.Get(Of String)("LaunchFolders").Split("|"c, True).Where(Function(E) E <> ""))
            Dim Registered As Boolean = Entries.Any(
                Function(E) E.Contains(">") AndAlso PathUtils.IsSame(E.AfterFirst(">"), Folder))
            If Not Registered Then
                Entries.Add("森域长物>" & Folder)
                Settings.Set("LaunchFolders", Entries.Join("|"c))
                Logger.Info($"已注册森域长物游戏目录到 PCL：{Folder}")
            End If
            If Not McFolderList.Any(Function(F) PathUtils.IsSame(F.Location, Folder)) Then
                McFolderList.Add(New McFolder With {.Name = "森域长物", .Location = Folder, .Type = McFolder.Types.Custom})
            End If
            If SelectFolder Then
                Dim InstanceFolder As String = GetNeoLInstanceFolder()
                Dim SelectedInstance As McInstance = Nothing
                If FileUtils.Exists(InstanceFolder & NeoLInstanceName & ".json") Then
                    Dim Instance As McInstance = New McInstance(InstanceFolder).Load()
                    If Instance IsNot Nothing AndAlso Instance.State <> McInstance.McInstanceState.Error Then
                        SelectedInstance = Instance
                    End If
                End If
                RunInUiWait(Sub()
                                McFolderSelected = Folder
                                If SelectedInstance IsNot Nothing Then
                                    McInstanceSelected = SelectedInstance
                                    If FrmLaunchLeft IsNot Nothing Then
                                        FrmLaunchLeft.RefreshButtonsUI()
                                        FrmLaunchLeft.RefreshPage(False, False)
                                    End If
                                End If
                            End Sub)
            End If
        Catch ex As Exception
            Logger.Warn(ex, "确保森域长物固定游戏目录失败")
        End Try
        Return Folder
    End Function

    ''' <summary>
    ''' 注册森域长物游戏目录并切换到森域长物实例，同时刷新左侧启动页 UI。
    ''' </summary>
    Public Sub SwitchToNeoLInstance()
        Try
            Dim Folder As String = EnsureNeoLGameFolder()
            Dim InstanceFolder As String = GetNeoLInstanceFolder()
            Dim SelectedInstance As McInstance = Nothing
            If FileUtils.Exists(InstanceFolder & NeoLInstanceName & ".json") Then
                Dim Instance As McInstance = New McInstance(InstanceFolder).Load()
                If Instance IsNot Nothing AndAlso Instance.State <> McInstance.McInstanceState.Error Then
                    SelectedInstance = Instance
                End If
            End If
            RunInUiWait(Sub()
                            McFolderSelected = Folder
                            If SelectedInstance IsNot Nothing Then
                                McInstanceSelected = SelectedInstance
                            End If
                            If FrmLaunchLeft IsNot Nothing Then
                                FrmLaunchLeft.RefreshButtonsUI()
                                FrmLaunchLeft.RefreshPage(False, False)
                            End If
                        End Sub)
        Catch ex As Exception
            Logger.Warn(ex, "切换到森域长物实例失败")
        End Try
    End Sub

    ''' <summary>森域长物实例文件夹（以 \ 结尾），位于固定游戏目录下。</summary>
    Public Function GetNeoLInstanceFolder() As String
        Return GetNeoLGameFolder() & "versions\" & NeoLInstanceName & "\"
    End Function

    ''' <summary>当前选中的是否为森域长物实例。</summary>
    Public Function IsNeoLInstanceSelected() As Boolean
        Try
            If McInstanceSelected Is Nothing Then Return False
            If McInstanceSelected.Name <> NeoLInstanceName Then Return False
            Return PathUtils.IsSame(McInstanceSelected.PathVersion, GetNeoLInstanceFolder())
        Catch ex As Exception
            Logger.Warn(ex, "判断森域长物实例选中状态失败")
            Return McInstanceSelected IsNot Nothing AndAlso McInstanceSelected.Name = NeoLInstanceName
        End Try
    End Function

    ''' <summary>本地已同步的整合包版本，无则空串。</summary>
    Public Function GetLocalPackVersion() As String
        Try
            Dim Folder As String = GetNeoLInstanceFolder()
            If Not DirectoryUtils.Exists(Folder) Then Return ""
            Return New PackSync().LoadLocalState(Folder).PackVersion
        Catch ex As Exception
            Logger.Warn(ex, "读取森域长物本地整合包版本失败")
            Return ""
        End Try
    End Function

    ''' <summary>整合包是否已装好：森域长物实例存在且本地 pack 状态有版本。</summary>
    Public Function IsPackInstalled() As Boolean
        Try
            If Not FileUtils.Exists(GetNeoLInstanceFolder() & NeoLInstanceName & ".json") Then Return False
            Return GetLocalPackVersion() <> ""
        Catch ex As Exception
            Logger.Warn(ex, "判断森域长物整合包安装状态失败")
            Return False
        End Try
    End Function

    Private Function GetManifestUrl() As String
        ModNeoL.EnsureMigrationSwitchAtLoaded()
        Try
            Dim Url As String = NeoLCore.RemoteConfig.Current?.Pack?.ManifestUrl
            If Not String.IsNullOrWhiteSpace(Url) Then Return Url.Trim()
        Catch ex As Exception
            Logger.Warn(ex, "读取远端配置清单地址失败，使用默认地址")
        End Try
        Return PackSync.DefaultManifestUrl
    End Function

    Private Sub GetServerInfo(ByRef ServerName As String, ByRef Address As String, ByRef Port As Integer)
        ServerName = DefaultServerName
        Address = DefaultServerAddress
        Port = DefaultServerPort
        Try
            Dim Server = NeoLCore.RemoteConfig.Current?.Server
            If Server Is Nothing Then Return
            If Not String.IsNullOrWhiteSpace(Server.Name) Then ServerName = Server.Name.Trim()
            If Not String.IsNullOrWhiteSpace(Server.Address) Then Address = Server.Address.Trim()
            If Server.Port > 0 Then Port = Server.Port
        Catch ex As Exception
            Logger.Warn(ex, "读取远端配置服务器地址失败，使用默认地址")
        End Try
    End Sub

    ''' <summary>服务器线路选择设置值：空串表示自动选择，否则为手动固定线路地址。</summary>
    Public Const ServerSelectionAuto As String = ""

    ''' <summary>读取当前生效的服务器线路列表（远端配置 entries；为空或异常时回退内置默认两条）。</summary>
    Public Function GetNeoLServerEntries() As List(Of RemoteServerEntry)
        Try
            Dim Entries = NeoLCore.RemoteConfig.Current?.Server?.Entries
            If Entries IsNot Nothing AndAlso Entries.Count > 0 Then
                Return New List(Of RemoteServerEntry)(Entries)
            End If
        Catch ex As Exception
            Logger.Warn(ex, "读取远端配置服务器线路列表失败，回退默认两条")
        End Try
        Return RemoteServer.CreateDefaultEntries()
    End Function

    ''' <summary>默认中转服务器入口地址（主机或 主机:端口），供兜底与兼容调用。</summary>
    Public Function GetNeoLDefaultRelayAddress() As String
        Try
            Dim Entries As List(Of RemoteServerEntry) = GetNeoLServerEntries()
            Dim Relay = Entries.FirstOrDefault(Function(E) E IsNot Nothing AndAlso Not E.IsDirect AndAlso Not String.IsNullOrWhiteSpace(E.Address))
            If Relay IsNot Nothing Then Return Relay.Address.Trim()
            Dim FirstValid = Entries.FirstOrDefault(Function(E) E IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(E.Address))
            If FirstValid IsNot Nothing Then Return FirstValid.Address.Trim()
        Catch ex As Exception
            Logger.Warn(ex, "读取默认中转服务器地址失败，使用内置兜底地址")
        End Try
        Dim ServerName As String = Nothing, Address As String = Nothing, Port As Integer = 0
        GetServerInfo(ServerName, Address, Port)
        Return ServersDat.BuildServerAddress(Address, Port)
    End Function

    ''' <summary>默认（frp）服务器入口地址（主机或 主机:端口），保留兼容接口。</summary>
    Public Function GetNeoLFrpServerAddress() As String
        Return GetNeoLDefaultRelayAddress()
    End Function

    ''' <summary>IPv6 直连服务器入口地址，保留兼容接口。</summary>
    Public Function GetNeoLV6ServerAddress() As String
        Try
            Dim Entries As List(Of RemoteServerEntry) = GetNeoLServerEntries()
            Dim Direct = Entries.FirstOrDefault(Function(E) E IsNot Nothing AndAlso E.IsDirect AndAlso Not String.IsNullOrWhiteSpace(E.Address))
            If Direct IsNot Nothing Then Return Direct.Address.Trim()
            Dim Addr As String = NeoLCore.RemoteConfig.Current?.Server?.Ipv6Address
            If Not String.IsNullOrWhiteSpace(Addr) Then Return Addr.Trim()
        Catch ex As Exception
            Logger.Warn(ex, "读取远端配置 IPv6 服务器地址失败，使用默认地址")
        End Try
        Return DefaultServerV6Address
    End Function

    ''' <summary>读取持久化的服务器线路选择（空串表示自动选择，非空表示手动固定的线路地址）。</summary>
    Public Function GetSavedServerSelection() As String
        Try
            Dim Saved As String = If(Settings.Get(Of String)("NeoLServerSelection"), "").Trim()
            If String.Equals(Saved, "auto", StringComparison.OrdinalIgnoreCase) Then Return ServerSelectionAuto
            Return Saved
        Catch ex As Exception
            Logger.Warn(ex, "读取服务器线路选择设置失败，按自动选择处理")
            Return ServerSelectionAuto
        End Try
    End Function

    ''' <summary>持久化服务器线路选择（空串恢复自动选择，非空固定对应线路地址）。</summary>
    Public Sub SetSavedServerSelection(Address As String)
        Try
            Dim Normalized As String = If(Address, "").Trim()
            If String.Equals(Normalized, "auto", StringComparison.OrdinalIgnoreCase) Then Normalized = ServerSelectionAuto
            Settings.Set("NeoLServerSelection", Normalized)
        Catch ex As Exception
            Logger.Warn(ex, "保存服务器线路选择设置失败")
        End Try
    End Sub

    ''' <summary>查找当前持久化手动选择对应的线路条目；自动模式或列表不含该地址时返回 Nothing。</summary>
    Public Function GetSelectedManualServerEntry(Optional Entries As IReadOnlyList(Of RemoteServerEntry) = Nothing) As RemoteServerEntry
        Dim Saved As String = GetSavedServerSelection()
        If String.IsNullOrEmpty(Saved) Then Return Nothing
        Dim List As IReadOnlyList(Of RemoteServerEntry) = If(Entries, GetNeoLServerEntries())
        Return List.FirstOrDefault(Function(E) E IsNot Nothing AndAlso String.Equals(E.Address, Saved, StringComparison.OrdinalIgnoreCase))
    End Function

    ''' <summary>
    ''' 非阻塞获取当前生效服务器地址（供复制按钮与卡片摘要使用）：
    ''' 手动模式直接返回固定线路地址；自动模式按给定测速快照（或默认规则）返回自动选中地址。
    ''' </summary>
    Public Function GetEffectiveServerAddress(Optional Batch As ServerProbeBatch = Nothing) As String
        Dim Fallback As String = GetNeoLDefaultRelayAddress()
        Try
            Dim Entries As List(Of RemoteServerEntry) = GetNeoLServerEntries()
            Dim Manual As RemoteServerEntry = GetSelectedManualServerEntry(Entries)
            If Manual IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Manual.Address) Then
                Return Manual.Address.Trim()
            End If
            Dim EffectiveBatch As ServerProbeBatch = If(Batch, ServerProbe.GetCachedBatch(Entries, allowExpired:=True))
            Dim Chosen As RemoteServerEntry = ServerProbe.ChooseBestEntry(Entries, EffectiveBatch?.ResultsByAddress)
            If Chosen IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Chosen.Address) Then
                Return Chosen.Address.Trim()
            End If
        Catch ex As Exception
            Logger.Warn(ex, "获取当前生效服务器地址失败，兜底使用默认中转地址")
        End Try
        Return Fallback
    End Function

    Private Function FormatProbeResultForLog(Result As ServerProbeResult) As String
        If Result Is Nothing Then Return "无结果"
        If Result.Reachable Then
            Dim FamilyText As String = If(String.IsNullOrEmpty(Result.IpFamilyName), "", $"/{Result.IpFamilyName}")
            Return $"{Result.LatencyMs}ms{FamilyText}"
        End If
        Dim ErrText As String = If(String.IsNullOrWhiteSpace(Result.Error), "", $"({Result.Error})")
        Return $"不可达{ErrText}"
    End Function

    Private Function FormatBatchForLog(Entries As IReadOnlyList(Of RemoteServerEntry), Batch As ServerProbeBatch) As String
        If Entries Is Nothing OrElse Entries.Count = 0 Then Return "无条目"
        Return String.Join(" | ", Entries.Select(Function(E) $"{E.Badge}({E.Address})={FormatProbeResultForLog(Batch?.GetResult(E.Address))}"))
    End Function

    ''' <summary>
    ''' 直达进服用的当前生效服务器地址：
    ''' 1. 手动选中具体线路时直接固定返回该地址（不可达也不自动切）；
    ''' 2. 自动选择模式通过 ServerProbe 多线路选路（命中 10 分钟缓存立即返回，否则同步等待最多约 2 秒）；
    ''' 3. 任何异常或超时兜底返回默认中转地址，不阻塞启动超过约 2 秒。
    ''' </summary>
    Public Function GetNeoLServerAddress() As String
        Dim FallbackAddress As String = GetNeoLDefaultRelayAddress()
        Try
            Dim Entries As List(Of RemoteServerEntry) = GetNeoLServerEntries()
            Dim Manual As RemoteServerEntry = GetSelectedManualServerEntry(Entries)
            If Manual IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Manual.Address) Then
                Dim ManualAddr As String = Manual.Address.Trim()
                Logger.Info($"[NeoL选路] 手动固定线路：{Manual.Badge}({ManualAddr})")
                Return ManualAddr
            End If

            Dim Batch As ServerProbeBatch = ServerProbe.GetCachedOrProbeAll(Entries, ServerProbe.SyncWaitTimeoutMs)
            If Batch Is Nothing Then
                Logger.Info($"[NeoL选路] 测速超时或无缓存，兜底使用默认中转入口：{FallbackAddress}")
                Return FallbackAddress
            End If
            Dim Chosen As RemoteServerEntry = ServerProbe.ChooseBestEntry(Entries, Batch.ResultsByAddress)
            Dim ChosenAddr As String = If(Chosen IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Chosen.Address),
                                          Chosen.Address.Trim(), FallbackAddress)
            Logger.Info($"[NeoL选路] 自动模式 {FormatBatchForLog(Entries, Batch)} → 选用 {Chosen?.Badge}({ChosenAddr})")
            Return ChosenAddr
        Catch ex As Exception
            Logger.Warn(ex, $"[NeoL选路] 选路异常，兜底使用默认中转入口：{FallbackAddress}")
            Return FallbackAddress
        End Try
    End Function

    ''' <summary>
    ''' 后台异步并行测速全部服务器线路并预热 10 分钟缓存（供主页加载/手动刷新调用，不阻塞 UI）。
    ''' </summary>
    Public Async Function ProbeServersAsync(Optional ForceRefresh As Boolean = False) As Task(Of ServerProbeBatch)
        Dim Entries As List(Of RemoteServerEntry) = GetNeoLServerEntries()
        Try
            Dim Batch As ServerProbeBatch = Await ServerProbe.ProbeAllAsync(Entries, ForceRefresh)
            If Batch IsNot Nothing Then
                Logger.Info($"[NeoL测速] {FormatBatchForLog(Entries, Batch)} → 自动推荐 {Batch.ChosenEntry?.Badge}({Batch.ChosenAddress})")
            End If
            Return Batch
        Catch ex As Exception
            Logger.Warn(ex, "[NeoL测速] 后台服务器测速失败")
            Return Nothing
        End Try
    End Function

    ''' <summary>
    ''' 按服务器线路列表将各入口预置进实例的 servers.dat（名称含徽标，地址变更时更新对应条目）。
    ''' 实例尚不存在时跳过。返回是否全部写入成功。
    ''' </summary>
    Public Function EnsureNeoLServerEntry() As Boolean
        Try
            Dim Folder As String = GetNeoLInstanceFolder()
            If Not DirectoryUtils.Exists(Folder) Then Return False
            Dim Entries As List(Of RemoteServerEntry) = GetNeoLServerEntries()
            If Entries.Count = 0 Then Return False
            Dim AllOk As Boolean = True
            For Each Entry In Entries
                If Entry Is Nothing OrElse String.IsNullOrWhiteSpace(Entry.Address) Then Continue For
                Dim DisplayName As String = If(String.IsNullOrWhiteSpace(Entry.Badge),
                                               DefaultServerName,
                                               $"森域长物 · {Entry.Badge.Trim()}")
                Dim Ok As Boolean = ServersDat.EnsureServerEntry(Folder, DisplayName, Entry.Address.Trim(), DefaultServerPort)
                If Not Ok Then
                    Logger.Warn($"预置森域长物服务器到 servers.dat 失败：{DisplayName} ({Entry.Address})")
                    AllOk = False
                End If
            Next
            Return AllOk
        Catch ex As Exception
            Logger.Warn(ex, "预置森域长物服务器条目失败")
            Return False
        End Try
    End Function

    ''' <summary>
    ''' 启动前确保 Xaero 地图多地址目录联接（junction），使不同服务器入口共享同一份地图与路标。
    ''' 任何异常仅记日志与提示，不阻断游戏启动。
    ''' </summary>
    Public Sub EnsureXaeroMapLinks(Optional GameAlreadyRunning As Boolean = False)
        If GameAlreadyRunning Then
            Logger.Info("[Xaero联接] 检测到游戏进程仍在运行，跳过本次联接检查")
            Return
        End If
        Try
            Dim Entries As List(Of RemoteServerEntry) = GetNeoLServerEntries()
            Dim Addresses As New List(Of String)
            If Entries IsNot Nothing Then
                For Each Entry In Entries
                    If Entry IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Entry.Address) Then
                        Addresses.Add(Entry.Address.Trim())
                    End If
                Next
            End If
            Dim Result As XaeroLinkResult = XaeroLink.EnsureLinked(
                GetNeoLInstanceFolder(),
                Addresses,
                Sub(M As String) Logger.Info("[Xaero联接] " & M))
            If Result IsNot Nothing AndAlso Not Result.Success AndAlso Not Result.Skipped Then
                Logger.Warn($"[Xaero联接] 联接失败：{Result.Message}")
                RunInUi(Sub() Hint("Xaero 地图联接失败，已尝试还原，不影响启动。详情见日志。", HintType.Red))
            End If
        Catch ex As Exception
            Logger.Warn(ex, "[Xaero联接] 执行 Xaero 地图联接时发生异常")
        End Try
    End Sub

#End Region

#Region "更新检测"

    ''' <summary>
    ''' 检查整合包是否有更新。断网/清单拉取失败时返回 HasUpdate=False（放行启动）。
    ''' </summary>
    Public Async Function CheckPackUpdateAsync() As Task(Of PackUpdateInfo)
        Dim Info As New PackUpdateInfo With {.LatestVersion = GetLocalPackVersion()}
        Try
            Try
                Await ModNeoL.EnsureRemoteConfigAsync()
            Catch ex As Exception
                Logger.Warn(ex, "拉取远端配置失败，整合包更新检测使用已有配置")
            End Try
            Dim Manifest As PackManifest = Await New PackSync(GetManifestUrl()).FetchManifestAsync()
            If Manifest Is Nothing Then Return Info '断网放行
            Info.LatestVersion = Manifest.PackVersion
            Info.HasUpdate = Not String.Equals(Manifest.PackVersion, GetLocalPackVersion(), StringComparison.OrdinalIgnoreCase)
            If Info.HasUpdate Then
                Try
                    Info.Force = (NeoLCore.RemoteConfig.Current?.Pack?.ForceUpdate).GetValueOrDefault(False)
                Catch ex As Exception
                    Logger.Warn(ex, "读取整合包强制更新标记失败")
                End Try
            End If
            Return Info
        Catch ex As Exception
            Logger.Warn(ex, "整合包更新检测失败，按无更新处理")
            Return New PackUpdateInfo With {.HasUpdate = False, .LatestVersion = GetLocalPackVersion()}
        End Try
    End Function

    ''' <summary>
    ''' 启动前完整性自检：核心前置（如 Fabric API）缺失/损坏的相对路径列表；
    ''' 断网拉不到清单返回 Nothing（无法判定，放行）。实例不存在返回空表（走一键安装流程）。
    ''' </summary>
    Public Async Function VerifyCoreFilesAsync() As Task(Of List(Of String))
        Try
            Dim Folder As String = GetNeoLInstanceFolder()
            If Not FileUtils.Exists(Folder & NeoLInstanceName & ".json") Then Return New List(Of String)()
            Dim Instance As McInstance = New McInstance(Folder).Load()
            Dim GameDir As String = If(Instance IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Instance.PathIndie),
                                       Instance.PathIndie, Folder)
            Return Await New PackSync(GetManifestUrl()).VerifyCoreFilesAsync(GameDir)
        Catch ex As Exception
            Logger.Warn(ex, "森域长物核心文件自检失败，按无法判定处理")
            Return Nothing
        End Try
    End Function

#End Region

#Region "一键同步安装"

    '显卡名称列表（WMI 晚绑定，失败返回空表；检测不到则不默认启用光影）。
    Private Function GetGpuNames() As List(Of String)
        Dim Names As New List(Of String)
        Try
            Dim Service = GetObject("winmgmts:\\.\root\cimv2")
            For Each Item In Service.ExecQuery("SELECT Name FROM Win32_VideoController")
                Dim Name As String = CStr(Item.Name)
                If Not String.IsNullOrWhiteSpace(Name) Then Names.Add(Name.Trim())
            Next
            Logger.Info($"检测到显卡：{String.Join("、", Names)}")
        Catch ex As Exception
            Logger.Warn(ex, "检测显卡失败，光影不默认启用")
        End Try
        Return Names
    End Function



    Private Sub ReportProgress(Progress As Action(Of String, Double), Text As String, Ratio As Double)
        If Progress Is Nothing Then Return
        Try
            Progress.Invoke(Text, Ratio)
        Catch ex As Exception
            Logger.Warn(ex, "森域长物同步进度回调失败")
        End Try
    End Sub

    ''' <summary>
    ''' 一键同步：装 Minecraft + Fabric「森域长物」实例（已装且版本一致则跳过，版本不一致走修改安装），
    ''' 模组同步进实例 mods，预置服务器，准备 Java（26.3 需 Java 25，PCL 按版本 JSON 的
    ''' javaVersion 自动选择/下载），最后设为当前选中版本。
    ''' progress(状态文字, 0~1，-1 表示不确定)。返回是否全部完成。
    ''' </summary>
    Public Async Function SyncAllAsync(Progress As Action(Of String, Double)) As Task(Of Boolean)
        Await SyncSemaphore.WaitAsync()
        Try
            Return Await SyncAllInnerAsync(Progress)
        Finally
            SyncSemaphore.Release()
        End Try
    End Function

    Private Async Function SyncAllInnerAsync(Progress As Action(Of String, Double)) As Task(Of Boolean)
        Try
            '同步前先记录状态：仅首次安装或当前未选任何实例时，同步末尾才自动切到森域长物
            Dim WasInstalled As Boolean = IsPackInstalled()
            Dim HadSelection As Boolean = McInstanceSelected IsNot Nothing

            ReportProgress(Progress, "正在获取整合包清单...", -1)
            Try
                Await ModNeoL.EnsureRemoteConfigAsync()
            Catch ex As Exception
                Logger.Warn(ex, "拉取远端配置失败，同步使用已有配置")
            End Try

            Dim Syncer As New PackSync(GetManifestUrl())
            Dim Manifest As PackManifest = Await Syncer.FetchManifestAsync()
            If Manifest Is Nothing Then
                ReportProgress(Progress, "无法拉取远端清单，已保留本地现有版本", -1)
                Return False
            End If

            Dim NeoLFolder As String = EnsureNeoLGameFolder()
            Dim McVersion As String = If(String.IsNullOrWhiteSpace(Manifest.Minecraft), DefaultMinecraftVersion, Manifest.Minecraft.Trim())
            Dim FabricVersion As String = If(Manifest.Loader Is Nothing OrElse String.IsNullOrWhiteSpace(Manifest.Loader.Version),
                                             DefaultFabricVersion, Manifest.Loader.Version.Trim())
            Dim InstanceFolder As String = GetNeoLInstanceFolder()
            Logger.Info($"森域长物同步开始：Minecraft {McVersion} / Fabric {FabricVersion} / 整合包 v{Manifest.PackVersion}，实例 {InstanceFolder}")

            '---------- 安装或修改实例 ----------
            Dim Instance As McInstance = Nothing
            Dim JsonPath As String = InstanceFolder & NeoLInstanceName & ".json"
            Dim NeedInstall As Boolean = True
            Dim NeedModify As Boolean = False
            If FileUtils.Exists(JsonPath) Then
                Dim Existing As McInstance = New McInstance(InstanceFolder).Load()
                If Existing.State <> McInstance.McInstanceState.Error AndAlso
                   Existing.Version.VanillaName = McVersion AndAlso
                   Existing.Version.ModLoaderVersions.ContainsKey(ModLoaders.Fabric) AndAlso
                   Existing.Version.ModLoaderVersions(ModLoaders.Fabric) = FabricVersion Then
                    NeedInstall = False
                    Instance = Existing
                    Logger.Info("森域长物实例已存在且版本一致，跳过游戏安装")
                Else
                    NeedModify = True
                    Instance = Existing
                    Logger.Info($"森域长物实例已存在但版本不一致（当前 {Existing.Version.VanillaName}），将进行修改安装")
                End If
            End If

            If NeedInstall Then
                '强制版本隔离：模组、servers.dat、存档都进实例目录，不与朋友其他版本共用
                Try
                    Settings.Set("VersionArgumentIndieV2", True, Instance:=New McInstance(InstanceFolder))
                Catch ex As Exception
                    Logger.Warn(ex, "设置森域长物版本隔离失败")
                End Try

                'Fabric API 已在整合包清单的模组中，这里不让 PCL 另外下载，避免重复
                Dim Components As New McComponents(
                    minecraftVersion:=McVersion,
                    optiFineEntry:=Nothing,
                    forgeVersion:=Nothing,
                    neoForgeVersion:=Nothing,
                    fabricVersion:=FabricVersion,
                    fabricApiVersion:=Nothing,
                    optiFabricVersion:=Nothing,
                    liteLoaderVersion:=Nothing)
                Dim Request As New McInstallRequest With {
                    .NewInstanceName = NeoLInstanceName,
                    .InstanceFolder = InstanceFolder,
                    .Components = Components,
                    .MinecraftJson = Nothing '由 PCL 按版本 ID 从版本清单（BMCLAPI/官方源）查找
                }

                ReportProgress(Progress, $"正在安装 Minecraft {McVersion} + Fabric {FabricVersion}...", 0.05)
                'McInstallLoadersGet / McLibListGet / DlClientAssetIndexGet / McAssetsFixList 内部读取 McFolderSelected
                '以决定 libraries 与 assets 目录；仅在需要安装/修改游戏时临时指向森域长物目录，结束后立即恢复原目录（不动 McInstanceSelected）。
                Dim PreviousFolder As String = McFolderSelected
                Dim NeedTempFolderSwitch As Boolean = Not PathUtils.IsSame(PreviousFolder, NeoLFolder)
                If NeedTempFolderSwitch Then
                    Logger.Info($"安装森域长物游戏文件期间临时切换 McFolderSelected：{PreviousFolder} → {NeoLFolder}")
                    McFolderSelected = NeoLFolder
                End If
                Dim InstallOk As Boolean
                Try
                    If NeedModify Then
                        InstallOk = Await RunModificationInstallAsync(Request, Instance, Progress)
                    Else
                        InstallOk = Await RunFreshInstallAsync(Request, InstanceFolder, Progress)
                    End If
                Finally
                    If NeedTempFolderSwitch AndAlso Not String.IsNullOrWhiteSpace(PreviousFolder) Then
                        McFolderSelected = PreviousFolder
                        Logger.Info($"森域长物游戏文件安装结束，已恢复 McFolderSelected：{PreviousFolder}")
                    End If
                End Try
                If Not InstallOk Then Return False

                Instance = New McInstance(InstanceFolder).Load()
                If Instance.State = McInstance.McInstanceState.Error Then
                    ReportProgress(Progress, "游戏安装完成但实例加载失败：" & Instance.Info, -1)
                    Return False
                End If
            End If

            '确保版本隔离（老实例或设置被改过时也纠正），游戏目录即实例目录
            Try
                Settings.Set("VersionArgumentIndieV2", True, Instance:=Instance)
            Catch ex As Exception
                Logger.Warn(ex, "设置森域长物版本隔离失败")
            End Try
            Dim GameDir As String = Instance.PathIndie

            '---------- 同步模组 ----------
            ReportProgress(Progress, "正在同步整合包模组...", 0.55)
            AddHandler Syncer.ProgressChanged,
                Sub(Sender, E) ReportProgress(Progress, E.Message, 0.55 + 0.35 * Math.Max(0, Math.Min(1, E.Progress)))
            AddHandler Syncer.StatusChanged,
                Sub(Sender, Message) ReportProgress(Progress, Message, -1)
            ModNeoLPack.MigrateCustomForNewContent(Manifest)
            Syncer.SourcePreference = ModNeoLPack.DownloadSource()
            Syncer.BatchDownloadHandler = CreatePackBatchDownloadHandler()
            Dim SelectedIds As HashSet(Of String) = ModNeoLPack.GetSelectedIds(Manifest)
            Dim Result As PackSyncResult = Await Syncer.SyncAsync(GameDir, SelectedIds,
                GetGpuNames(), ModNeoLPack.EffectivePreset() = ModNeoLPack.PresetFull)
            If Not Result.Success Then
                ReportProgress(Progress, Result.Message, -1)
                Return False
            End If
            ModNeoLPack.SaveSyncedIdsSnapshot(SelectedIds)
            LastSyncedManifest = Manifest

            '---------- 预置服务器 ----------
            ReportProgress(Progress, "正在预置服务器列表...", 0.92)
            If Not EnsureNeoLServerEntry() Then
                RunInUi(Sub() Hint("预置森域长物服务器列表失败，可手动添加服务器 " & GetNeoLFrpServerAddress(), HintType.Red))
            End If

            '---------- 准备 Java ----------
            'Minecraft 26.3 的版本 JSON 声明 javaVersion.majorVersion=25（java-runtime-epsilon），
            'PCL 的 GetJavaRequirement 会据此要求 Java 25+，SelectOrDownloadJava 找不到时
            '从 Mojang Java 运行时列表自动下载；这里提前触发，免得首次启动才等下载。
            ReportProgress(Progress, "正在准备 Java（Minecraft " & McVersion & " 需要 Java 25，首次可能需要下载）...", -1)
            Dim JavaReady As Boolean = False
            Try
                Dim ChosenJava As Java = Await Task.Run(Function() SelectOrDownloadJava(Instance, True))
                JavaReady = ChosenJava IsNot Nothing
                If JavaReady Then Logger.Info($"森域长物 Java 已就绪：{ChosenJava}")
            Catch ex As Exception
                Logger.Warn(ex, "提前准备 Java 失败，将在启动游戏时再处理")
            End Try
            If Not JavaReady Then
                Logger.Warn("未能提前准备好 Java，启动游戏时 PCL 会再次尝试选择/下载")
            End If

            '---------- 设为选中版本 ----------
            '仅首次安装（同步前森域长物未装好）或当前未选中任何实例时切换；老用户更新且当前选了别的包时保持不动
            If Not WasInstalled OrElse Not HadSelection OrElse McInstanceSelected Is Nothing Then
                ReportProgress(Progress, "正在设为当前选中版本...", 0.98)
                SwitchToNeoLInstance()
            Else
                Logger.Info("森域长物更新同步完成，保持当前已选实例不变")
            End If

            ReportProgress(Progress, $"同步完成（v{Manifest.PackVersion}）：{Result.Message}", 1)
            Logger.Info("森域长物同步完成")
            Return True
        Catch ex As Exception
            Logger.Error(ex, "森域长物同步失败")
            ReportProgress(Progress, "同步失败（已保留旧版）：" & ex.Message, -1)
            Return False
        End Try
    End Function

    ''' <summary>全新安装：构造 PCL 合并安装加载器并等待完成，进度映射到 0.05~0.55。</summary>
    Private Async Function RunFreshInstallAsync(Request As McInstallRequest, InstanceFolder As String,
                                                Progress As Action(Of String, Double)) As Task(Of Boolean)
        Dim Loader As LoaderCombo(Of String)
        Try
            Loader = New LoaderCombo(Of String)(NeoLInstanceName & " 安装", McInstallLoadersGet(Request)) With {
                .OnStateChanged = AddressOf McInstallState}
        Catch ex As Exception
            Logger.Error(ex, "构造森域长物安装任务失败")
            ReportProgress(Progress, "开始安装失败：" & ex.Message, -1)
            Return False
        End Try
        RunInUi(Sub()
                    LoaderTaskbarAdd(Loader)
                    FrmMain.BtnExtraDownload.ShowRefresh()
                    FrmMain.BtnExtraDownload.Ribble()
                End Sub)
        Loader.Start(InstanceFolder)
        Await WaitLoaderAsync(Loader, Progress, "正在安装游戏")
        If Loader.State = LoadState.Finished Then Return True
        ReportProgress(Progress, "游戏安装失败：" & If(Loader.Error?.Message, "未知错误"), -1)
        Return False
    End Function

    ''' <summary>已有实例版本不一致：走 PCL 修改安装，并等待其加载器完成。</summary>
    Private Async Function RunModificationInstallAsync(Request As McInstallRequest, Instance As McInstance,
                                                       Progress As Action(Of String, Double)) As Task(Of Boolean)
        Dim BeforeUuids As New HashSet(Of Integer)(LoaderTaskbar.ToList().Select(Function(L) L.Uuid))
        If Not McModificationStart(Request, Instance) Then
            ReportProgress(Progress, "开始修改安装失败，详见日志", -1)
            Return False
        End If
        'McModificationStart 不返回加载器，从任务栏里找新建的那个
        Dim Loader As LoaderBase = Nothing
        For i As Integer = 1 To 50
            Loader = LoaderTaskbar.ToList().FirstOrDefault(
                Function(L) Not BeforeUuids.Contains(L.Uuid) AndAlso L.Name = NeoLInstanceName & " 修改")
            If Loader IsNot Nothing Then Exit For
            Await Task.Delay(200)
        Next
        If Loader Is Nothing Then
            ReportProgress(Progress, "修改安装已开始但未能跟踪进度，请等任务栏任务完成后再同步一次", -1)
            Return False
        End If
        Await WaitLoaderAsync(Loader, Progress, "正在修改安装游戏")
        If Loader.State = LoadState.Finished Then Return True
        ReportProgress(Progress, "修改安装失败：" & If(Loader.Error?.Message, "未知错误"), -1)
        Return False
    End Function


    ''' <summary>
    ''' 整合包批量下载：调用 PCL 下载引擎（LoaderDownload，多线程并发、断点续传、
    ''' 失败重试、进度），每文件三条路径按序作下载源，引擎内自动切换；
    ''' 下载到 .neoltmp，成败由 PackSync 逐个校验 sha256 后移入，失败文件其自动重试/兜底。
    ''' </summary>
    Private Function CreatePackBatchDownloadHandler() As PackDownloadBatchHandler
        Return Async Function(Requests, Progress, Ct) As Task
                   Dim Files As New List(Of NetFile)
                   For Each Request In Requests
                       Dim Checker As New FileChecker With {
                           .ActualSize = If(Request.Size > 0, Request.Size, -1),
                           .Hash = If(String.IsNullOrWhiteSpace(Request.Sha256), Nothing, Request.Sha256)}
                       Files.Add(New NetFile(Request.Urls, Request.TempPath, Checker))
                   Next
                   Dim Loader As New LoaderDownload("森域长物整合包下载", Files)
                   Logger.Info($"森域长物整合包批量下载开始：{Files.Count} 个文件（PCL 下载引擎）")
                   Loader.Start()
                   While Loader.State = LoadState.Loading OrElse Loader.State = LoadState.Waiting
                       If Ct.IsCancellationRequested Then
                           Loader.Cancel()
                           Exit While
                       End If
                       If Progress IsNot Nothing Then
                           Try
                               Progress.Invoke(Math.Max(0, Math.Min(1, Loader.Progress)),
                                               $"正在下载整合包文件（{Math.Round(Loader.Progress * 100)}%）...")
                           Catch ex As Exception
                               Logger.Warn(ex, "整合包下载进度回调失败")
                           End Try
                       End If
                       Await Task.Delay(250)
                   End While
                   Logger.Info($"森域长物整合包批量下载结束：状态 {Loader.State}" &
                               If(Loader.Error Is Nothing, "", "，错误 " & Loader.Error.Message))
               End Function
    End Function

    Private Async Function WaitLoaderAsync(Loader As LoaderBase, Progress As Action(Of String, Double),
                                           Label As String) As Task
        While Loader.State = LoadState.Loading OrElse Loader.State = LoadState.Waiting
            Dim Ratio As Double = 0.05 + 0.5 * Math.Max(0, Math.Min(1, Loader.Progress))
            ReportProgress(Progress, $"{Label}（{Math.Round(Loader.Progress * 100)}%）...", Ratio)
            Await Task.Delay(250)
        End While
    End Function

#End Region

End Module
