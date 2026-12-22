Imports System.Reflection
Imports System.Windows.Threading

Public Class Application

    '开始
    Private Sub Application_Startup(sender As Object, e As StartupEventArgs) Handles Me.Startup
        Try
            '最早阶段：在 MeloongCore.Main.Init / Logger 初始化 / 任何读配置之前，迁移旧 exe 旁 PCL\ 目录到 %LOCALAPPDATA%\PCL-NeoL\PCL\
            Dim IsUtilityArgs As Boolean = e.Args.Contains("--update") OrElse e.Args.Contains("--gpu") OrElse e.Args.Contains("--memory")
            Dim MigrateLogMessage As String = Nothing
            Dim MigrateLogIsWarn As Boolean = False
            If Not IsUtilityArgs Then
                MigratePclFolderIfNeeded(MigrateLogMessage, MigrateLogIsWarn)
            End If
            '核心初始化
            MeloongCore.Main.Init("PCL")
            MeloongCore.Wpf.Main.Init()
            If Not IsUtilityArgs Then '若是通过命令行调用，则不检查单例、不轮换日志（#9137）
                WaitingMutex(e)
                Logger.Instance = New PclLogger With {.logFolder = NeoLCore.PclPaths.PclFolder, .MinLevel = If(ModeDebug, LogLevel.Trace, LogLevel.Info)}
                If Not String.IsNullOrEmpty(MigrateLogMessage) Then
                    If MigrateLogIsWarn Then
                        Logger.Warn(MigrateLogMessage)
                    Else
                        Logger.Info(MigrateLogMessage)
                    End If
                End If
            End If
            '提升主线程优先级
            Thread.CurrentThread.Priority = ThreadPriority.Highest
            '执行开发版测试
            If BuildType = BuildTypes.Debug Then
                Try
                    ModDevelop.Start()
                Catch ex As Exception
                    Logger.Error(ex, "开发者模式测试出错", LogBehavior.Alert)
                End Try
            End If
            '检查 .NET Framework 版本
            Try
                If CInt(RegistryUtils.TryRead("HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Release", 999999)) < 528040 Then OldEnvironmentAssert()
            Catch ex As Exception
                Logger.Warn(ex, "检查 .NET Framework 版本失败")
            End Try
            '修复 WPF 字体加载（#3467）
            Try
                Dim _unused As New FormattedText("", Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Fonts.SystemTypefaces.First, 96, New MyColor, DPI)
            Catch ex As UriFormatException
                Environment.SetEnvironmentVariable("windir", Environment.GetEnvironmentVariable("SystemRoot"), EnvironmentVariableTarget.User)
                Dim _unused As New FormattedText("", Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Fonts.SystemTypefaces.First, 96, New MyColor, DPI)
            End Try
            '检查参数调用
            If e.Args.Length > 0 Then
                If e.Args(0) = "--update" Then
                    '自动更新
                    UpdateReplace(e.Args(1), e.Args(2).Trim(""""), e.Args(3).Trim(""""), e.Args(4))
                    Environment.Exit(ProcessReturnValues.TaskDone)
                ElseIf e.Args(0) = "--gpu" Then
                    '调整显卡设置
                    Try
                        SetGPUPreference(e.Args(1).Trim(""""))
                        Environment.Exit(ProcessReturnValues.TaskDone)
                    Catch ex As Exception
                        Environment.Exit(ProcessReturnValues.Fail)
                    End Try
                ElseIf e.Args(0) = "--memory" Then
                    '内存优化
                    Dim Ram = My.Computer.Info.AvailablePhysicalMemory
                    Try
                        PageOtherTest.MemoryOptimizeInternal(False)
                    Catch ex As Exception
                        MsgBox(ex.Message, MsgBoxStyle.Critical, "内存优化失败")
                        Environment.Exit(-1)
                    End Try
                    If My.Computer.Info.AvailablePhysicalMemory < Ram Then '避免 ULong 相减出现负数
                        Environment.Exit(0)
                    Else
                        Environment.Exit((My.Computer.Info.AvailablePhysicalMemory - Ram) / 1024) '返回清理的内存量（K）
                    End If
                End If
            End If
            '初始化文件结构
            Try
                DirectoryUtils.Create(NeoLCore.PclPaths.PclFolder & "Pictures\")
                DirectoryUtils.Create(NeoLCore.PclPaths.PclFolder & "Musics\")
                CheckPermissionWithException(NeoLCore.PclPaths.PclFolder)
            Catch ex As Exception
                MsgBox($"PCL 没有对配置文件夹的权限（{NeoLCore.PclPaths.PclFolder}），请尝试：" & vbCrLf &
                  "1. 检查杀毒软件或系统安全设置是否拦截了该目录的写入权限。" & vbCrLf &
                  $"2. 尝试删除或重命名 {NeoLCore.PclPaths.PclFolder} 文件夹后再启动 PCL。" & vbCrLf &
                  "3. 右键 PCL 选择属性，打开 兼容性 中的 以管理员身份运行此程序。",
                MsgBoxStyle.Critical, "运行环境错误")
                Environment.[Exit](ProcessReturnValues.Cancel)
            End Try
RetryCacheCheck:
            Try
                DirectoryUtils.Create(PathTemp)
                CheckPermissionWithException(PathTemp)
            Catch ex As Exception
                If PathUtils.IsSame(PathTemp, Path.GetTempPath() & "PCL\") Then
                    MyMsgBox("PCL 无法访问缓存文件夹，可能导致程序出错或无法正常使用！" & vbCrLf & vbCrLf & "错误原因：" & ex.GetDisplay(True), "缓存文件夹不可用")
                Else
                    MyMsgBox("手动设置的缓存文件夹不可用，PCL 将使用默认缓存文件夹。" & vbCrLf & vbCrLf & "错误原因：" & ex.GetDisplay(True), "缓存文件夹不可用")
                    Settings.Set("SystemSystemCache", "")
                    PathTemp = Path.GetTempPath() & "PCL\"
                    GoTo RetryCacheCheck
                End If
            End Try
            DirectoryUtils.Create(PathTemp & "Cache\")
            DirectoryUtils.Create(Paths.AppDataThenName)
            '设置 ToolTipService 默认值
            ToolTipService.InitialShowDelayProperty.OverrideMetadata(GetType(DependencyObject), New FrameworkPropertyMetadata(100))
            '设置网络配置默认值
            ServicePointManager.Expect100Continue = False
            ServicePointManager.DefaultConnectionLimit = 10000
            ServicePointManager.UseNagleAlgorithm = False
            ServicePointManager.EnableDnsRoundRobin = True
            ServicePointManager.ReusePort = True
            If Environment.OSVersion.Version < New Version(6, 2) Then 'Windows 7 回退（#8519）
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Ssl3 Or SecurityProtocolType.Tls Or SecurityProtocolType.Tls11 Or SecurityProtocolType.Tls12
            End If
            '设置初始窗口
            If Settings.Get(Of Boolean)("UiLauncherLogo") Then
                FrmStart = New SplashScreen("Images\icon.ico")
                FrmStart.Show(False, True)
            End If
            '基础信息
            Logger.Info($"程序版本：{VersionDisplay} ({VersionCode}{If(CommitHash = "", "", $"，#{CommitHash}")})")
            If BuildType = BuildTypes.Snapshot Then
                Logger.Info($"识别码：{Identify}{If(ThemeCheckOne(9), "，已解锁反馈主题", "，未解锁反馈主题")}")
            Else
                Logger.Info($"识别码：{Identify}")
            End If
            Logger.Info($"程序路径：{PathExe}")
            Logger.Info($"系统编码：{Encoding.Default.HeaderName} ({Encoding.Default.CodePage}, GBK={IsGBKEncoding})")
            Logger.Info($"管理员权限：{WindowsUtils.HasAdminRole()}")
            '检测异常环境
            If Paths.Base.Contains(Path.GetTempPath()) OrElse Paths.Base.Contains("AppData\Local\Temp\") Then
                MyMsgBox("请将 PCL 从压缩包中解压后再使用！" & vbCrLf & "如果不会解压，可以在网上寻找教程。", "需要解压！", "我知道了", IsWarn:=True, ForceWait:=True)
                FormMain.EndProgramForce(ProcessReturnValues.Cancel)
            End If
            If Not Environment.Is64BitOperatingSystem Then
                MyMsgBox("PCL 和新版 Minecraft 均不再支持 32 位系统，请重装为 64 位系统后再进行游戏！", "环境警告", "我知道了", IsWarn:=True, ForceWait:=True)
                FormMain.EndProgramForce(ProcessReturnValues.Cancel)
            End If
            '计时
            Logger.Info($"第一阶段加载用时：{GetTimeMs() - ApplicationStartTick} ms")
            ApplicationStartTick = GetTimeMs()
            AniControlEnabled += 1
        Catch ex As Exception
            Dim FilePath As String = Nothing
            Try
                FilePath = PathExe
            Catch
            End Try
            MsgBox(ex.GetDisplay(True) & vbCrLf & "PCL 所在路径：" & If(String.IsNullOrEmpty(FilePath), "获取失败", FilePath), MsgBoxStyle.Critical, "PCL 初始化错误")
            FormMain.EndProgramForce(ProcessReturnValues.Exception)
        End Try
    End Sub

    ''' <summary>
    ''' 启动最早期将旧版 exe 旁 PCL\ 目录迁移至 %LOCALAPPDATA%\PCL-NeoL\PCL\。
    ''' 任一步失败不删旧目录，并将 NeoLCore.PclPaths.PclFolder 指回旧路径，保证绝不搬一半删一半。
    ''' </summary>
    Private Shared Sub MigratePclFolderIfNeeded(ByRef LogMessage As String, ByRef LogIsWarn As Boolean)
        Dim NewDir As String = NeoLCore.PclPaths.GetDefaultPclFolder()
        Dim OldDir As String = PathUtils.AddSlashSuffix(Path.Combine(PathUtils.RemoveSlashSuffix(Paths.Base), "PCL"))
        Dim NewTrim As String = PathUtils.RemoveSlashSuffix(NewDir)
        Dim OldTrim As String = PathUtils.RemoveSlashSuffix(OldDir)

        'exe 本身就在目标父目录下（或 LocalApplicationData 不可用已回退）：同路径直接用，不搬不删
        If PathUtils.IsSame(OldTrim, NewTrim) Then
            NeoLCore.PclPaths.PclFolder = NewDir
            Try
                Directory.CreateDirectory(NewTrim)
            Catch ex As Exception
                LogIsWarn = True
                LogMessage = $"创建 PCL 配置目录失败（{NewDir}）：{ex.Message}"
            End Try
            Return
        End If

        '旧目录不存在：直接建新目录并使用，exe 旁不再生成任何文件
        If Not Directory.Exists(OldTrim) Then
            Try
                Directory.CreateDirectory(NewTrim)
                NeoLCore.PclPaths.PclFolder = NewDir
            Catch ex As Exception
                NeoLCore.PclPaths.PclFolder = OldDir
                LogIsWarn = True
                LogMessage = $"创建新 PCL 配置目录失败（{NewDir}），本次回退旧路径（{OldDir}）：{ex.Message}"
            End Try
            Return
        End If

        '旧目录存在：分「新目录不存在（整体搬迁）」与「新旧并存（只补搬缺失关键项后删旧目录）」
        Dim NewExistedBefore As Boolean = Directory.Exists(NewTrim)
        Try
            If Not NewExistedBefore Then
                Dim NewParent As String = Path.GetDirectoryName(NewTrim)
                If Not String.IsNullOrEmpty(NewParent) Then Directory.CreateDirectory(NewParent)
                Dim MovedDirectly As Boolean = False
                Try
                    Directory.Move(OldTrim, NewTrim)
                    MovedDirectly = True
                Catch ex As IOException
                    '跨卷或占用时回退为递归复制 → 校验 → 原子移走并删除旧目录
                End Try
                Dim CleanupWarn As String = Nothing
                If Not MovedDirectly Then
                    CopyDirectoryRecursive(OldTrim, NewTrim, Overwrite:=True)
                    VerifyMigratedItems(OldTrim, NewTrim, RequireExactSizeForAll:=True)
                    CleanupWarn = RemoveDirectoryAtomically(OldTrim)
                End If
                NeoLCore.PclPaths.PclFolder = NewDir
                LogIsWarn = Not String.IsNullOrEmpty(CleanupWarn)
                LogMessage = $"已将 PCL 配置目录从 {OldDir} 迁移至 {NewDir}" &
                    If(MovedDirectly, "（直接移动）", "（复制校验后迁移）") &
                    If(String.IsNullOrEmpty(CleanupWarn), "", $"；{CleanupWarn}")
            Else
                Dim CopiedFiles As New List(Of String)
                SupplementMissingKeyItems(OldTrim, NewTrim, CopiedFiles)
                VerifyMigratedItems(OldTrim, NewTrim, RequireExactSizeForAll:=False, CopiedRelativePaths:=CopiedFiles)
                Dim CleanupWarn As String = RemoveDirectoryAtomically(OldTrim)
                NeoLCore.PclPaths.PclFolder = NewDir
                LogIsWarn = Not String.IsNullOrEmpty(CleanupWarn)
                LogMessage = $"新旧 PCL 配置目录并存，已补搬 {CopiedFiles.Count} 个缺失关键文件至 {NewDir} 并清理旧目录 {OldDir}" &
                    If(String.IsNullOrEmpty(CleanupWarn), "", $"；{CleanupWarn}")
            End If
        Catch ex As Exception
            '若新目录原本不存在且本次搬迁失败（旧目录仍完整保留），清理未完成的新目录以便下次干净重试
            If Not NewExistedBefore AndAlso Directory.Exists(OldTrim) AndAlso Directory.Exists(NewTrim) Then
                Try
                    DeleteDirectoryForce(NewTrim)
                Catch
                End Try
            End If
            NeoLCore.PclPaths.PclFolder = OldDir
            LogIsWarn = True
            LogMessage = $"迁移 PCL 配置目录失败（{OldDir} → {NewDir}），已保留旧目录并用旧路径启动，下次启动再试：{ex.Message}"
        End Try
    End Sub

    Private Shared Sub CopyDirectoryRecursive(SourceDir As String, DestDir As String, Overwrite As Boolean)
        Directory.CreateDirectory(DestDir)
        For Each SubDir In Directory.GetDirectories(SourceDir)
            Dim Name As String = Path.GetFileName(SubDir)
            CopyDirectoryRecursive(SubDir, Path.Combine(DestDir, Name), Overwrite)
        Next
        For Each SrcFile In Directory.GetFiles(SourceDir)
            Dim Name As String = Path.GetFileName(SrcFile)
            Dim DstFile As String = Path.Combine(DestDir, Name)
            If Overwrite OrElse Not File.Exists(DstFile) Then
                File.Copy(SrcFile, DstFile, Overwrite)
            End If
        Next
    End Sub

    Private Shared Sub SupplementMissingKeyItems(OldDir As String, NewDir As String, CopiedRelativePaths As List(Of String))
        Dim OldSetup As String = Path.Combine(OldDir, "Setup.ini")
        Dim NewSetup As String = Path.Combine(NewDir, "Setup.ini")
        If File.Exists(OldSetup) AndAlso Not File.Exists(NewSetup) Then
            File.Copy(OldSetup, NewSetup, False)
            CopiedRelativePaths.Add("Setup.ini")
        End If
        For Each KeySub As String In {"Pictures", "Musics"}
            Dim OldSub As String = Path.Combine(OldDir, KeySub)
            If Not Directory.Exists(OldSub) Then Continue For
            Dim NewSub As String = Path.Combine(NewDir, KeySub)
            Directory.CreateDirectory(NewSub)
            SupplementDirectoryMissingFiles(OldSub, NewSub, KeySub, CopiedRelativePaths)
        Next
    End Sub

    Private Shared Sub SupplementDirectoryMissingFiles(OldDir As String, NewDir As String, RelPrefix As String, CopiedRelativePaths As List(Of String))
        For Each SubDir In Directory.GetDirectories(OldDir)
            Dim Name As String = Path.GetFileName(SubDir)
            Dim DstSub As String = Path.Combine(NewDir, Name)
            Directory.CreateDirectory(DstSub)
            SupplementDirectoryMissingFiles(SubDir, DstSub, Path.Combine(RelPrefix, Name), CopiedRelativePaths)
        Next
        For Each SrcFile In Directory.GetFiles(OldDir)
            Dim Name As String = Path.GetFileName(SrcFile)
            Dim DstFile As String = Path.Combine(NewDir, Name)
            If Not File.Exists(DstFile) Then
                File.Copy(SrcFile, DstFile, False)
                CopiedRelativePaths.Add(Path.Combine(RelPrefix, Name))
            End If
        Next
    End Sub

    Private Shared Sub VerifyMigratedItems(OldDir As String, NewDir As String, RequireExactSizeForAll As Boolean,
                                           Optional CopiedRelativePaths As List(Of String) = Nothing)
        Dim CopiedSet As New HashSet(Of String)(If(CopiedRelativePaths, Enumerable.Empty(Of String)()), StringComparer.OrdinalIgnoreCase)
        Dim OldSetup As String = Path.Combine(OldDir, "Setup.ini")
        If File.Exists(OldSetup) Then
            Dim NewSetup As String = Path.Combine(NewDir, "Setup.ini")
            If Not File.Exists(NewSetup) Then Throw New IOException("迁移校验失败：新目录缺少 Setup.ini")
            If (RequireExactSizeForAll OrElse CopiedSet.Contains("Setup.ini")) AndAlso
               New FileInfo(OldSetup).Length <> New FileInfo(NewSetup).Length Then
                Throw New IOException("迁移校验失败：Setup.ini 文件大小不一致")
            End If
        End If
        For Each KeySub As String In {"Pictures", "Musics"}
            Dim OldSub As String = Path.Combine(OldDir, KeySub)
            If Not Directory.Exists(OldSub) Then Continue For
            Dim NewSub As String = Path.Combine(NewDir, KeySub)
            If Not Directory.Exists(NewSub) Then Throw New IOException($"迁移校验失败：新目录缺少 {KeySub}")
            Dim OldPrefix As String = PathUtils.AddSlashSuffix(OldSub)
            For Each OldFile In Directory.GetFiles(OldSub, "*", SearchOption.AllDirectories)
                Dim RelInSub As String = OldFile.Substring(OldPrefix.Length)
                Dim NewFile As String = Path.Combine(NewSub, RelInSub)
                If Not File.Exists(NewFile) Then Throw New IOException($"迁移校验失败：新目录缺少 {KeySub}\{RelInSub}")
                Dim FullRel As String = Path.Combine(KeySub, RelInSub)
                If (RequireExactSizeForAll OrElse CopiedSet.Contains(FullRel)) AndAlso
                   New FileInfo(OldFile).Length <> New FileInfo(NewFile).Length Then
                    Throw New IOException($"迁移校验失败：{KeySub}\{RelInSub} 文件大小不一致")
                End If
            Next
        Next
    End Sub

    ''' <summary>
    ''' 先在同一父目录下原子改名（若旧目录内任一文件被占用或无权限则立即抛异常且旧目录完整不动），
    ''' 改名成功后再彻底删除临时目录；若后续删除临时目录遇瞬时异常，返回告警文本而不回退已完成的迁移。
    ''' </summary>
    Private Shared Function RemoveDirectoryAtomically(TargetDir As String) As String
        Dim ParentDir As String = Path.GetDirectoryName(TargetDir)
        Dim TempDir As String = Path.Combine(ParentDir, Path.GetFileName(TargetDir) & ".neol_migrating_" & Guid.NewGuid().ToString("N"))
        Directory.Move(TargetDir, TempDir)
        Try
            DeleteDirectoryForce(TempDir)
            Return Nothing
        Catch ex As Exception
            Return $"旧目录已移出但清理临时目录失败（{TempDir}）：{ex.Message}"
        End Try
    End Function

    Private Shared Sub DeleteDirectoryForce(TargetDir As String)
        If Not Directory.Exists(TargetDir) Then Return
        For Each FilePath In Directory.GetFiles(TargetDir, "*", SearchOption.AllDirectories)
            Try
                Dim Attr = File.GetAttributes(FilePath)
                If (Attr And FileAttributes.ReadOnly) = FileAttributes.ReadOnly Then
                    File.SetAttributes(FilePath, Attr And Not FileAttributes.ReadOnly)
                End If
            Catch
            End Try
        Next
        For Each DirPath In Directory.GetDirectories(TargetDir, "*", SearchOption.AllDirectories)
            Try
                Dim Attr = File.GetAttributes(DirPath)
                If (Attr And FileAttributes.ReadOnly) = FileAttributes.ReadOnly Then
                    File.SetAttributes(DirPath, Attr And Not FileAttributes.ReadOnly)
                End If
            Catch
            End Try
        Next
        Try
            Dim RootAttr = File.GetAttributes(TargetDir)
            If (RootAttr And FileAttributes.ReadOnly) = FileAttributes.ReadOnly Then
                File.SetAttributes(TargetDir, RootAttr And Not FileAttributes.ReadOnly)
            End If
        Catch
        End Try
        Dim LastEx As Exception = Nothing
        For Attempt As Integer = 1 To 3
            Try
                Directory.Delete(TargetDir, True)
                Return
            Catch ex As IOException
                LastEx = ex
                Thread.Sleep(100)
            End Try
        Next
        If LastEx IsNot Nothing Then Throw LastEx
    End Sub
    ''' <summary>
    ''' 要求程序以单例运行。
    ''' 如果已在运行，则将其窗口拖出来并播放提示音，然后结束当前进程。
    ''' </summary>
    Private Shared Sub WaitingMutex(e As StartupEventArgs)
        If BuildType = BuildTypes.Debug Then Return
        Try
            Dim MutexCreatedNew As Boolean
            PclMutex = New Mutex(True, "PCL_SingletonMutex", MutexCreatedNew)
            If MutexCreatedNew Then Return
            Logger.Warn("已有一个 PCL 实例正在运行")
            '等待已有的 PCL 退出
            If e.Args.Length > 0 AndAlso e.Args(0) = "--wait" Then
                Try
                    If PclMutex.WaitOne(10000) Then Return '等待至多 10 秒
                Catch Ignored As AbandonedMutexException
                    Return '已有实例异常退出，继续启动
                End Try
            End If
            '将已有的 PCL 窗口拖出来
            Dim WindowHwnd As IntPtr = FindWindow(Nothing, "Plain Craft Launcher　")
            If WindowHwnd = IntPtr.Zero Then WindowHwnd = FindWindow(Nothing, "Plain Craft Launcher 2　")
            If WindowHwnd <> IntPtr.Zero Then ShowWindowToTop(WindowHwnd)
            '播放提示音并退出
            Beep()
            Environment.[Exit](ProcessReturnValues.Cancel)
        Catch ex As Exception
            Logger.Warn(ex, "单例检查失败")
        End Try
    End Sub
    Private Shared PclMutex As Mutex

    '结束
    Private Sub Application_SessionEnding(sender As Object, e As SessionEndingCancelEventArgs) Handles Me.SessionEnding
        FrmMain?.EndProgram(False)
    End Sub

    '异常
    Private Sub Application_DispatcherUnhandledException(sender As Object, e As DispatcherUnhandledExceptionEventArgs) Handles Me.DispatcherUnhandledException
        On Error Resume Next
        '触发页面的 Dispatcher
        If FrmMain?.PageLeft IsNot Nothing AndAlso TypeOf FrmMain.PageLeft Is IDispatcherUnhandledException Then
            CType(FrmMain.PageLeft, IDispatcherUnhandledException).DispatcherUnhandledException(sender, e)
            If e.Handled Then Return
        End If
        If FrmMain?.PageRight IsNot Nothing AndAlso TypeOf FrmMain.PageRight Is IDispatcherUnhandledException Then
            CType(FrmMain.PageRight, IDispatcherUnhandledException).DispatcherUnhandledException(sender, e)
            If e.Handled Then Return
        End If
        '正常处理
        e.Handled = True
        If IsProgramEnding Then Return
        FeedbackInfo()
        Dim Detail As String = e.Exception.GetDisplay(True)
        If Detail.Contains("System.Windows.Threading.Dispatcher.Invoke") OrElse Detail.Contains("MS.Internal.AppModel.ITaskbarList.HrInit") OrElse Detail.Contains("未能加载文件或程序集") OrElse
           Detail.Contains(".NET Framework") Then ' “自动错误判断” 的结果分析
            OldEnvironmentAssert(e.Exception)
        Else
            Logger.Error(e.Exception, "程序出现未知错误", LogBehavior.AlertThenCrash)
        End If
    End Sub
    Private Shared Sub OldEnvironmentAssert(Optional ex As Exception = Nothing)
        OpenWebsite("https://dotnet.microsoft.com/zh-cn/download/dotnet-framework/thank-you/net48-offline-installer")
        If ex Is Nothing Then
            Logger.Error($"你的 .NET Framework 版本过低或损坏，请下载并重新安装 .NET Framework 4.8！{vbCrLf}若安装失败，可以先卸载高版本的 .NET Framework 然后再试。", LogBehavior.AlertThenCrash)
        Else
            Logger.Error(ex, $"你的 .NET Framework 版本过低或损坏，请下载并重新安装 .NET Framework 4.8！{vbCrLf}若安装失败，可以先卸载高版本的 .NET Framework 然后再试。", LogBehavior.AlertThenCrash)
        End If
    End Sub

    '动态 DLL 加载
    Private Sub New() '这里必须尽早调用，且不能使用任何库，否则加载 MeloongCore 就会导致崩溃
        Static Prefixes As String() = {"NAudio.Core", "NAudio.WinMM", "NAudio", "Newtonsoft.Json", "Ookii.Dialogs.Wpf", "Imazen.WebP", "CacheCow.Common", "CacheCow.Client.FileStore", "CacheCow.Client", "ThrottleDebounce", "System.Net.Http.Formatting", "Microsoft.Win32.Registry", "PCLCS", "MeloongCore.Wpf", "MeloongCore", "NeoLCore", "MumbleSharp", "protobuf-net"}
        Static LoadedAssemblies As New ConcurrentDictionary(Of String, Lazy(Of Assembly))(StringComparer.Ordinal) '缓存
        AddHandler AppDomain.CurrentDomain.AssemblyResolve,
        Function(sender As Object, Args As ResolveEventArgs) As Assembly
            Dim Prefix As String = Prefixes.FirstOrDefault(Function(p) Args.Name.StartsWith(p, StringComparison.Ordinal))
            If Prefix Is Nothing Then Return Nothing
            Dim LazyAssembly = LoadedAssemblies.GetOrAdd(Prefix, Function(p) New Lazy(Of Assembly)(
            Function()
                Dim LoadedAssembly = Assembly.Load(DirectCast(My.Resources.ResourceManager.GetObject(p), Byte()))
                If p = "Imazen.WebP" Then ExtractLibwebp() 'WebP 特判
                Return LoadedAssembly
            End Function, LazyThreadSafetyMode.ExecutionAndPublication))
            Return LazyAssembly.Value
        End Function
    End Sub
    Private Shared Sub ExtractLibwebp() '这个方法会调用 ModBase，进而调用 MeloongCore，所以不能放在 New 里
        SetDllDirectory(PathUtils.RemoveSlashSuffix(PathPure.Value))
        Try
            ExtractResources(PathPure.Value & "libwebp.dll", "libwebp64")
        Catch ex As Exception
            Logger.Warn(ex, "写入 libwebp.dll 失败") '防止同时加载多个图片时，同时写入文件导致文件占用，进而导致崩溃
        End Try
    End Sub
    Private Declare Function SetDllDirectory Lib "kernel32" Alias "SetDllDirectoryA" (lpPathName As String) As Boolean

    '控件模板事件
    Private Sub MyIconButton_Click(sender As Object, e As EventArgs)
        Select Case Settings.Get(Of McLoginType)("LoginType")
            Case McLoginType.Ms
                '微软
                Dim MsJson As JObject = Settings.Get(Of String)("LoginMsJson").DeserializeJson()
                MsJson.Remove(sender.Tag)
                Settings.Set("LoginMsJson", MsJson.ToString(Newtonsoft.Json.Formatting.None))
                If FrmLoginMs.ComboAccounts.SelectedItem Is sender.Parent Then FrmLoginMs.ComboAccounts.SelectedIndex = 0
                FrmLoginMs.ComboAccounts.Items.Remove(sender.Parent)
            Case McLoginType.Legacy
                '离线
                Dim Names As New List(Of String)
                Names.AddRange(Settings.Get(Of String)("LoginLegacyName").ToString.Split("¨"))
                Names.Remove(sender.Tag)
                Settings.Set("LoginLegacyName", Names.Join("¨"c))
                FrmLoginLegacy.ComboName.ItemsSource = Names
                FrmLoginLegacy.ComboName.Text = If(Names.Any, Names(0), "")
            Case Else
                '第三方
                Dim Token As String = Settings.Get(Of McLoginType)("LoginType").ToString()
                Dim Dict As New Dictionary(Of String, String)
                Dim Names As New List(Of String)
                Dim Passs As New List(Of String)
                If Not Settings.Get(Of String)("Login" & Token & "Email") = "" Then Names.AddRange(Settings.Get(Of String)("Login" & Token & "Email").Split("¨"))
                If Not Settings.Get(Of String)("Login" & Token & "Pass") = "" Then Passs.AddRange(Settings.Get(Of String)("Login" & Token & "Pass").Split("¨"))
                For i = 0 To Names.Count - 1
                    Dict.Add(Names(i), Passs(i))
                Next
                Dict.Remove(sender.Tag)
                Settings.Set("Login" & Token & "Email", Dict.Keys.Join("¨"c))
                Settings.Set("Login" & Token & "Pass", Dict.Values.Join("¨"c))
                Select Case Token
                    Case "Nide"
                        FrmLoginNide.ComboName.ItemsSource = Dict.Keys
                        FrmLoginNide.ComboName.Text = If(Dict.Keys.Any, Dict.Keys(0), "")
                        FrmLoginNide.TextPass.Password = If(Dict.Values.Any, Dict.Values(0), "")
                    Case "Auth"
                        FrmLoginAuth.ComboName.ItemsSource = Dict.Keys
                        FrmLoginAuth.ComboName.Text = If(Dict.Keys.Any, Dict.Keys(0), "")
                        FrmLoginAuth.TextPass.Password = If(Dict.Values.Any, Dict.Values(0), "")
                End Select
        End Select
    End Sub

End Class
