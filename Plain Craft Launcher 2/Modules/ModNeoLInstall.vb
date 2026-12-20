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

    Private ReadOnly SyncSemaphore As New SemaphoreSlim(1, 1)

    Public Class PackUpdateInfo
        Public HasUpdate As Boolean = False
        Public LatestVersion As String = ""
        Public Force As Boolean = False
    End Class

#Region "基础信息"

    ''' <summary>森域长物实例文件夹（以 \ 结尾）。</summary>
    Public Function GetNeoLInstanceFolder() As String
        Return McFolderSelected & "versions\" & NeoLInstanceName & "\"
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

    ''' <summary>直达进服用的服务器地址（主机或 主机:端口），来自远端配置。</summary>
    Public Function GetNeoLServerAddress() As String
        Dim ServerName As String = Nothing, Address As String = Nothing, Port As Integer = 0
        GetServerInfo(ServerName, Address, Port)
        Return ServersDat.BuildServerAddress(Address, Port)
    End Function

    ''' <summary>
    ''' 把森域长物服务器预置进实例的 servers.dat（地址变更时更新该条目）。
    ''' 实例尚不存在时跳过。返回是否成功。
    ''' </summary>
    Public Function EnsureNeoLServerEntry() As Boolean
        Try
            Dim Folder As String = GetNeoLInstanceFolder()
            If Not DirectoryUtils.Exists(Folder) Then Return False
            Dim ServerName As String = Nothing, Address As String = Nothing, Port As Integer = 0
            GetServerInfo(ServerName, Address, Port)
            Dim Ok As Boolean = ServersDat.EnsureServerEntry(Folder, ServerName, Address, Port)
            If Not Ok Then Logger.Warn("预置森域长物服务器到 servers.dat 失败（文件可能损坏，未覆盖原文件）")
            Return Ok
        Catch ex As Exception
            Logger.Warn(ex, "预置森域长物服务器条目失败")
            Return False
        End Try
    End Function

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
                Dim InstallOk As Boolean
                If NeedModify Then
                    InstallOk = Await RunModificationInstallAsync(Request, Instance, Progress)
                Else
                    InstallOk = Await RunFreshInstallAsync(Request, InstanceFolder, Progress)
                End If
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
            Dim Result As PackSyncResult = Await Syncer.SyncAsync(GameDir, ModNeoLPack.GetSelectedIds(Manifest),
                GetGpuNames(), ModNeoLPack.EffectivePreset() = ModNeoLPack.PresetFull)
            If Not Result.Success Then
                ReportProgress(Progress, Result.Message, -1)
                Return False
            End If

            '---------- 预置服务器 ----------
            ReportProgress(Progress, "正在预置服务器列表...", 0.92)
            If Not EnsureNeoLServerEntry() Then
                RunInUi(Sub() Hint("预置森域长物服务器列表失败，可手动添加服务器 " & GetNeoLServerAddress(), HintType.Red))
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
            ReportProgress(Progress, "正在设为当前选中版本...", 0.98)
            Dim SelectedInstance As McInstance = Instance
            RunInUiWait(Sub()
                            McInstanceSelected = SelectedInstance
                            If FrmLaunchLeft IsNot Nothing Then
                                FrmLaunchLeft.RefreshButtonsUI()
                                FrmLaunchLeft.RefreshPage(False, False)
                            End If
                        End Sub)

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
