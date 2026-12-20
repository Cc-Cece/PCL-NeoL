Imports NeoLCore
Imports System.Windows.Shapes

Public Class PageOtherNeoL

    Private Shadows IsLoaded As Boolean = False
    Private IsInitializing As Boolean = False
    Private IsSyncRunning As Boolean = False
    Private IsManifestRefreshing As Boolean = False
    Private IsVoiceBusy As Boolean = False

    Private ReadOnly PackSyncer As New PackSync()
    Private ReadOnly InviteVerifier As New InviteClient()
    Private ReadOnly Voice As New VoiceClient()
    Private ReadOnly HotkeyHook As New GlobalHotkeyHook(GlobalHotkeyHook.VkF8)
    Private SyncCts As CancellationTokenSource

    Private Shared ReadOnly BrushIdle As New SolidColorBrush(Color.FromRgb(&H9E, &H9E, &H9E))
    Private Shared ReadOnly BrushSpeaking As New SolidColorBrush(Color.FromRgb(&H2E, &HCC, &H71))
    Private Shared ReadOnly BrushMuted As New SolidColorBrush(Color.FromRgb(&HE5, &H39, &H35))

    Private Sub PageOtherNeoL_Loaded(sender As Object, e As RoutedEventArgs) Handles Me.Loaded
        '重复加载部分
        PanBack.ScrollToHome()
        RefreshTargetDirLabel()

        '非重复加载部分
        If IsLoaded Then Return
        IsLoaded = True

        InitEvents()
        LoadSavedSettings()
        ApplyHotkeyState()
        RefreshManifestAsync()
    End Sub

    Private Sub InitEvents()
        AddHandler PackSyncer.ProgressChanged, AddressOf OnPackProgressChanged
        AddHandler PackSyncer.StatusChanged, AddressOf OnPackStatusChanged

        AddHandler Voice.StatusChanged, AddressOf OnVoiceStatusChanged
        AddHandler Voice.LogMessage, Sub(sender, message) Logger.Info("[NeoL语音] " & message)
        AddHandler Voice.MembersChanged, AddressOf OnVoiceMembersChanged
        AddHandler Voice.SpeakingChanged, AddressOf OnVoiceSpeakingChanged

        AddHandler HotkeyHook.HotkeyDown, AddressOf OnGlobalPttDown
        AddHandler HotkeyHook.HotkeyUp, AddressOf OnGlobalPttUp
        AddHandler HotkeyHook.HookError, AddressOf OnGlobalHotkeyError
    End Sub

    Private Sub LoadSavedSettings()
        IsInitializing = True
        Try
            TextInviteCode.Text = Settings.Get(Of String)("NeoLInviteCode")

            Dim VoiceMode As Integer = Settings.Get(Of Integer)("NeoLVoiceMode")
            If VoiceMode = 1 Then
                RadioVoiceVad.Checked = True
                Voice.TransmitMode = VoiceTransmitMode.VoiceActivation
            Else
                RadioVoicePtt.Checked = True
                Voice.TransmitMode = VoiceTransmitMode.PushToTalk
            End If

            CheckPttHotkey.Checked = Settings.Get(Of Boolean)("NeoLPttHotkeyEnabled")
            UpdatePttControlsEnabled()
        Catch ex As Exception
            Logger.Warn(ex, "读取森域长物设置失败")
        Finally
            IsInitializing = False
        End Try
    End Sub

#Region "整合包同步"

    Private Function ResolveTargetGameDir() As String
        If McInstanceSelected IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(McInstanceSelected.PathIndie) Then
            Return McInstanceSelected.PathIndie
        End If
        Return McFolderSelected
    End Function

    Private Sub RefreshTargetDirLabel()
        Dim Dir As String = ResolveTargetGameDir()
        LabPackDir.Text = If(String.IsNullOrWhiteSpace(Dir), "未检测到游戏文件夹", Dir)
        LabPackDir.ToolTip = LabPackDir.Text
    End Sub

    Private Async Sub RefreshManifestAsync()
        If IsManifestRefreshing Then Return
        IsManifestRefreshing = True
        Try
            BtnPackRefresh.IsEnabled = False
            LabPackVersion.Text = "正在获取..."
            Dim Manifest As PackManifest = Await PackSyncer.FetchManifestAsync()
            ApplyManifestInfo(Manifest)
        Catch ex As Exception
            Logger.Warn(ex, "刷新整合包清单失败")
            LabPackVersion.Text = "获取失败（可离线启动）"
        Finally
            IsManifestRefreshing = False
            BtnPackRefresh.IsEnabled = Not IsSyncRunning
        End Try
    End Sub

    Private Sub ApplyManifestInfo(Manifest As PackManifest)
        Dim TargetDir As String = ResolveTargetGameDir()
        Dim LocalState As PackLocalState = PackSyncer.LoadLocalState(TargetDir)
        Dim LocalVerText As String = If(String.IsNullOrWhiteSpace(LocalState.PackVersion), "未同步", "v" & LocalState.PackVersion)

        If Manifest Is Nothing Then
            LabPackVersion.Text = $"远端不可达（本地：{LocalVerText}）"
            Return
        End If

        LabPackVersion.Text = $"v{Manifest.PackVersion}（本地：{LocalVerText}）"
        Dim LoaderText As String = If(Manifest.Loader IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Manifest.Loader.Type),
                                      $"{Manifest.Loader.Type} {Manifest.Loader.Version}", "原版")
        Dim ServerText As String = If(Manifest.Server IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Manifest.Server.Address),
                                      $" · 服务器 {Manifest.Server.Address}", "")
        LabPackEnv.Text = $"Minecraft {Manifest.Minecraft} / {LoaderText}{ServerText}"
        If Not String.IsNullOrWhiteSpace(Manifest.Changelog) Then
            LabPackChangelog.Text = Manifest.Changelog
        End If
    End Sub

    Private Async Sub BtnPackSync_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnPackSync.Click
        If IsSyncRunning Then Return

        Dim TargetDir As String = ResolveTargetGameDir()
        If String.IsNullOrWhiteSpace(TargetDir) Then
            Hint("请先在启动页选择一个有效的 Minecraft 文件夹", HintType.Red)
            Return
        End If

        IsSyncRunning = True
        BtnPackSync.IsEnabled = False
        BtnPackRefresh.IsEnabled = False
        BtnPackSync.Text = "同步中..."
        SetPackProgress(0)

        SyncCts?.Dispose()
        SyncCts = New CancellationTokenSource()

        Try
            Dim Result As PackSyncResult = Await PackSyncer.SyncAsync(TargetDir, SyncCts.Token)
            ApplyManifestInfo(Result.Manifest)
            LabPackStatus.Text = Result.Message
            If Result.Success Then
                SetPackProgress(1)
                Hint(Result.Message, HintType.Green)
            Else
                Hint(Result.Message, HintType.Red)
            End If
        Catch ex As Exception
            Logger.Warn(ex, "同步整合包异常")
            LabPackStatus.Text = "同步失败（已保留旧版）：" & ex.Message
            Hint("同步失败，已保留本地旧版", HintType.Red)
        Finally
            IsSyncRunning = False
            BtnPackSync.IsEnabled = True
            BtnPackRefresh.IsEnabled = True
            BtnPackSync.Text = "立即同步"
        End Try
    End Sub

    Private Sub BtnPackRefresh_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnPackRefresh.Click
        If IsSyncRunning Then Return
        RefreshTargetDirLabel()
        RefreshManifestAsync()
    End Sub

    Private Sub OnPackProgressChanged(sender As Object, e As PackSyncProgressEventArgs)
        RunInUi(Sub()
                    SetPackProgress(e.Progress)
                    If Not String.IsNullOrWhiteSpace(e.Message) Then
                        LabPackStatus.Text = e.Message
                    End If
                End Sub)
    End Sub

    Private Sub OnPackStatusChanged(sender As Object, message As String)
        RunInUi(Sub()
                    If Not String.IsNullOrWhiteSpace(message) Then
                        LabPackStatus.Text = message
                    End If
                End Sub)
    End Sub

    Private Sub SetPackProgress(Ratio As Double)
        Dim Clamped As Double = Math.Max(0, Math.Min(1, Ratio))
        ColPackProgressA.Width = New GridLength(Clamped, GridUnitType.Star)
        ColPackProgressB.Width = New GridLength(Math.Max(0.0001, 1 - Clamped), GridUnitType.Star)
    End Sub

#End Region

#Region "语音连接与控制"

    Private Sub TextInviteCode_ValidatedTextChanged(sender As Object, e As RoutedEventArgs) Handles TextInviteCode.ValidatedTextChanged
        If IsInitializing Then Return
        Settings.Set("NeoLInviteCode", TextInviteCode.Text.Trim())
    End Sub

    Private Async Sub BtnVoiceConnect_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnVoiceConnect.Click
        If IsVoiceBusy Then Return

        '已连接或重连中则断开
        If Voice.State <> VoiceConnectionState.Disconnected Then
            Voice.Disconnect()
            UpdateVoiceButtonState(VoiceConnectionState.Disconnected)
            UpdateSelfSpeakingUi(False)
            Return
        End If

        Dim Code As String = TextInviteCode.Text.Trim()
        If String.IsNullOrEmpty(Code) Then
            Hint("请输入邀请码后再连接语音", HintType.Red)
            Return
        End If
        Settings.Set("NeoLInviteCode", Code)

        IsVoiceBusy = True
        BtnVoiceConnect.IsEnabled = False
        LabVoiceStatus.Text = "正在验证邀请码..."

        Try
            Dim VerifyResult As InviteVerifyResult = Await InviteVerifier.VerifyAsync(Code)
            If Not VerifyResult.Ok Then
                LabVoiceStatus.Text = VerifyResult.ErrorMessage
                Hint(VerifyResult.ErrorMessage, HintType.Red)
                Return
            End If

            LabVoiceStatus.Text = $"身份已确认（{VerifyResult.Name}），正在连接语音频道..."
            Voice.Connect(VerifyResult.MumbleHost, VerifyResult.MumblePort, VerifyResult.Name)
        Catch ex As Exception
            Logger.Warn(ex, "连接语音异常")
            LabVoiceStatus.Text = "语音连接异常：" & ex.Message
            Hint("语音连接异常：" & ex.Message, HintType.Red)
        Finally
            IsVoiceBusy = False
            BtnVoiceConnect.IsEnabled = True
            UpdateVoiceButtonState(Voice.State)
        End Try
    End Sub

    Private Sub RadioVoicePtt_Check(sender As Object, e As RouteEventArgs) Handles RadioVoicePtt.Check
        If IsInitializing Then Return
        Voice.TransmitMode = VoiceTransmitMode.PushToTalk
        Settings.Set("NeoLVoiceMode", 0)
        UpdatePttControlsEnabled()
        ApplyHotkeyState()
    End Sub

    Private Sub RadioVoiceVad_Check(sender As Object, e As RouteEventArgs) Handles RadioVoiceVad.Check
        If IsInitializing Then Return
        Voice.PushToTalk = False
        Voice.TransmitMode = VoiceTransmitMode.VoiceActivation
        Settings.Set("NeoLVoiceMode", 1)
        UpdatePttControlsEnabled()
        ApplyHotkeyState()
    End Sub

    Private Sub CheckPttHotkey_Change(sender As Object, user As Boolean) Handles CheckPttHotkey.Change
        If IsInitializing Then Return
        Settings.Set("NeoLPttHotkeyEnabled", CheckPttHotkey.Checked)
        ApplyHotkeyState()
    End Sub

    Private Sub CheckVoiceMute_Change(sender As Object, user As Boolean) Handles CheckVoiceMute.Change
        If IsInitializing Then Return
        Voice.IsMuted = CheckVoiceMute.Checked
        UpdateSelfSpeakingUi(Voice.IsLocalSpeaking)
    End Sub

    Private Sub BtnPttHold_Down(sender As Object, e As MouseButtonEventArgs) Handles BtnPttHold.PreviewMouseLeftButtonDown
        If Voice.TransmitMode = VoiceTransmitMode.PushToTalk Then
            Voice.PushToTalk = True
        End If
    End Sub

    Private Sub BtnPttHold_Up(sender As Object, e As MouseButtonEventArgs) Handles BtnPttHold.PreviewMouseLeftButtonUp
        If Voice.PushToTalk Then
            Voice.PushToTalk = False
        End If
    End Sub

    Private Sub BtnPttHold_Leave(sender As Object, e As MouseEventArgs) Handles BtnPttHold.MouseLeave
        If Voice.PushToTalk Then
            Voice.PushToTalk = False
        End If
    End Sub

    Private Sub UpdatePttControlsEnabled()
        Dim IsPtt As Boolean = (Voice.TransmitMode = VoiceTransmitMode.PushToTalk)
        CheckPttHotkey.IsEnabled = IsPtt
        BtnPttHold.IsEnabled = IsPtt
    End Sub

    Private Sub ApplyHotkeyState()
        Try
            Dim ShouldEnable As Boolean = (Voice.TransmitMode = VoiceTransmitMode.PushToTalk) AndAlso CheckPttHotkey.Checked
            If ShouldEnable Then
                If Not HotkeyHook.Enable() Then
                    '钩子注册失败不崩溃，回退复选框状态
                    IsInitializing = True
                    CheckPttHotkey.Checked = False
                    IsInitializing = False
                End If
            Else
                HotkeyHook.Disable()
            End If
        Catch ex As Exception
            Logger.Warn(ex, "切换全局按键说话热键失败")
        End Try
    End Sub

    Private Sub OnGlobalPttDown(sender As Object, e As EventArgs)
        If Voice.TransmitMode = VoiceTransmitMode.PushToTalk Then
            Voice.PushToTalk = True
        End If
    End Sub

    Private Sub OnGlobalPttUp(sender As Object, e As EventArgs)
        If Voice.PushToTalk Then
            Voice.PushToTalk = False
        End If
    End Sub

    Private Sub OnGlobalHotkeyError(sender As Object, message As String)
        RunInUi(Sub()
                    Hint(message, HintType.Red)
                End Sub)
    End Sub

    Private Sub OnVoiceStatusChanged(sender As Object, e As VoiceStatusEventArgs)
        RunInUi(Sub()
                    LabVoiceStatus.Text = e.Message
                    UpdateVoiceButtonState(e.State)
                    If e.State = VoiceConnectionState.Disconnected Then
                        UpdateSelfSpeakingUi(False)
                    End If
                End Sub)
    End Sub

    Private Sub OnVoiceSpeakingChanged(sender As Object, e As VoiceSpeakingEventArgs)
        If Not e.IsSelf Then Return
        RunInUi(Sub()
                    UpdateSelfSpeakingUi(e.IsSpeaking)
                End Sub)
    End Sub

    Private Sub OnVoiceMembersChanged(sender As Object, members As IReadOnlyList(Of VoiceMemberInfo))
        RunInUi(Sub()
                    RenderMembers(members)
                End Sub)
    End Sub

    Private Sub UpdateVoiceButtonState(State As VoiceConnectionState)
        Select Case State
            Case VoiceConnectionState.Disconnected
                BtnVoiceConnect.Text = "连接语音"
                BtnVoiceConnect.ColorType = MyButton.ColorState.Highlight
                TextInviteCode.IsEnabled = True
            Case VoiceConnectionState.Connecting, VoiceConnectionState.Reconnecting
                BtnVoiceConnect.Text = "取消连接"
                BtnVoiceConnect.ColorType = MyButton.ColorState.Red
                TextInviteCode.IsEnabled = False
            Case VoiceConnectionState.Connected
                BtnVoiceConnect.Text = "断开语音"
                BtnVoiceConnect.ColorType = MyButton.ColorState.Red
                TextInviteCode.IsEnabled = False
        End Select
    End Sub

    Private Sub UpdateSelfSpeakingUi(IsSpeaking As Boolean)
        If Voice.IsMuted Then
            EllSelfSpeaking.Fill = BrushMuted
            LabSelfSpeaking.Text = "已静音"
        ElseIf IsSpeaking Then
            EllSelfSpeaking.Fill = BrushSpeaking
            LabSelfSpeaking.Text = "正在说话"
        Else
            EllSelfSpeaking.Fill = BrushIdle
            LabSelfSpeaking.Text = "未发声"
        End If
    End Sub

    Private Sub RenderMembers(Members As IReadOnlyList(Of VoiceMemberInfo))
        PanMembers.Children.Clear()

        If Members Is Nothing OrElse Members.Count = 0 Then
            LabMembersHeader.Text = "频道成员（0）"
            Dim EmptyTip As New TextBlock With {
                .Text = If(Voice.State = VoiceConnectionState.Connected, "频道内暂无其他成员", "未连接到语音频道"),
                .FontSize = 12,
                .Margin = New Thickness(0, 4, 0, 4)
            }
            EmptyTip.SetResourceReference(TextBlock.ForegroundProperty, "ColorBrushGray3")
            PanMembers.Children.Add(EmptyTip)
            Return
        End If

        LabMembersHeader.Text = $"频道成员（{Members.Count}）"
        For Each Member As VoiceMemberInfo In Members
            Dim Row As New StackPanel With {
                .Orientation = Orientation.Horizontal,
                .Margin = New Thickness(0, 4, 0, 4)
            }

            Dim Dot As New Ellipse With {
                .Width = 9,
                .Height = 9,
                .VerticalAlignment = VerticalAlignment.Center,
                .Margin = New Thickness(0, 0, 8, 0),
                .Fill = If(Member.IsMuted, BrushMuted, If(Member.IsSpeaking, BrushSpeaking, BrushIdle))
            }

            Dim DisplayName As String = Member.Name
            If Member.IsSelf Then DisplayName &= "（我）"
            If Member.IsMuted Then
                DisplayName &= " [已静音]"
            ElseIf Member.IsSpeaking Then
                DisplayName &= " [说话中]"
            End If

            Dim NameLab As New TextBlock With {
                .Text = DisplayName,
                .VerticalAlignment = VerticalAlignment.Center,
                .FontWeight = If(Member.IsSpeaking, FontWeights.Bold, FontWeights.Normal)
            }
            NameLab.SetResourceReference(TextBlock.ForegroundProperty, If(Member.IsSelf, "ColorBrush2", "ColorBrushGray1"))

            Row.Children.Add(Dot)
            Row.Children.Add(NameLab)
            PanMembers.Children.Add(Row)
        Next
    End Sub

#End Region

    ''' <summary>
    ''' 程序退出时释放全局键盘钩子、语音连接及同步任务。
    ''' </summary>
    Public Sub Cleanup()
        Try
            SyncCts?.Cancel()
            SyncCts?.Dispose()
            SyncCts = Nothing
        Catch
        End Try
        Try
            HotkeyHook.Dispose()
        Catch
        End Try
        Try
            Voice.Dispose()
        Catch
        End Try
    End Sub

End Class
