Imports NeoLCore

''' <summary>
''' 森域长物修改版的共享状态与入口（主页卡片与森域长物设置页共用）。
''' </summary>
Public Module ModNeoL

    ''' <summary>
    ''' 全启动器唯一的语音客户端实例，主页语音卡与森域长物设置页共用，避免重复连接。
    ''' </summary>
    Public Voice As New VoiceClient

    Private RemoteConfigLoadTask As Task = Nothing
    Private ReadOnly RemoteConfigLock As New Object
    Private MigrationInitialized As Boolean = False
    Private ReadOnly MigrationLock As New Object

    ''' <summary>
    ''' 从本地设置加载已缓存的迁移切换时间（migration.switchAt），并监听远端配置更新以写回缓存。
    ''' 应在首次拉取远端配置、整合包清单或语音地址前调用，重复调用无副作用。
    ''' </summary>
    Public Sub EnsureMigrationSwitchAtLoaded()
        SyncLock MigrationLock
            If MigrationInitialized Then Return
            MigrationInitialized = True
            Try
                Dim Saved As String = If(Settings.Get(Of String)("NeoLMigrationSwitchAt"), "").Trim()
                If Not String.IsNullOrEmpty(Saved) Then
                    MigrationEndpoints.SetSwitchAtOverride(Saved)
                End If
            Catch ex As Exception
                Logger.Warn(ex, "读取森域长物迁移切换时间缓存失败")
            End Try
            AddHandler RemoteConfig.Updated, AddressOf OnRemoteConfigUpdatedForMigration
        End SyncLock
    End Sub

    Private Sub OnRemoteConfigUpdatedForMigration(sender As Object, e As EventArgs)
        If Not RemoteConfig.LastLoadFromNetwork Then Return
        Try
            Dim Raw As String = If(RemoteConfig.Current?.Migration?.SwitchAt, "").Trim()
            If String.IsNullOrEmpty(Raw) Then
                Settings.Set("NeoLMigrationSwitchAt", "")
            ElseIf MigrationEndpoints.IsValidSwitchAt(Raw) Then
                Settings.Set("NeoLMigrationSwitchAt", Raw)
            End If
        Catch ex As Exception
            Logger.Warn(ex, "缓存森域长物迁移切换时间失败")
        End Try
    End Sub

    ''' <summary>
    ''' 确保远端配置已加载（直连拉取，失败读缓存/默认值，永不抛异常）。
    ''' 多次调用共用同一次加载；配置更新后通过 RemoteConfig.Updated 事件通知界面。
    ''' </summary>
    Public Async Function EnsureRemoteConfigAsync(Optional ForceReload As Boolean = False) As Task
        EnsureMigrationSwitchAtLoaded()
        SyncLock RemoteConfigLock
            If ForceReload Then RemoteConfigLoadTask = Nothing
            If RemoteConfigLoadTask Is Nothing Then
                Dim CacheDir As String = PathTemp & "Cache"
                Try
                    Directory.CreateDirectory(CacheDir)
                Catch ex As Exception
                    Logger.Warn(ex, "创建森域长物远端配置缓存目录失败")
                End Try
                RemoteConfigLoadTask = RemoteConfig.LoadAsync(CacheDir)
            End If
        End SyncLock
        Await RemoteConfigLoadTask
    End Function

    ''' <summary>
    ''' 是否为「老人」：森域长物整合包已装好。判定以 ModNeoLInstall.IsPackInstalled() 为准。
    ''' </summary>
    Public Function IsVeteran() As Boolean
        Try
            Return ModNeoLInstall.IsPackInstalled()
        Catch ex As Exception
            Logger.Warn(ex, "判断森域长物整合包安装状态失败，按新人处理")
            Return False
        End Try
    End Function

End Module
