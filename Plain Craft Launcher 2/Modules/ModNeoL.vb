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

    ''' <summary>
    ''' 确保远端配置已加载（直连拉取，失败读缓存/默认值，永不抛异常）。
    ''' 多次调用共用同一次加载；配置更新后通过 RemoteConfig.Updated 事件通知界面。
    ''' </summary>
    Public Async Function EnsureRemoteConfigAsync(Optional ForceReload As Boolean = False) As Task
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
