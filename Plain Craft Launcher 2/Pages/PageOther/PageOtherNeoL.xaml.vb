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
    '语音用全启动器唯一实例（主页语音卡与本页共用），不要在本页另建
    Private ReadOnly Property Voice As VoiceClient
        Get
            Return ModNeoL.Voice
        End Get
    End Property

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

        InitVoiceOverlayAndHotkeys()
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

        AddHandler ModNeoLOverlay.VoiceUiSync, AddressOf SyncVoiceUiFromSharedState
    End Sub

    Private Sub LoadSavedSettings()
        IsInitializing = True
        Try
            TextInviteCode.Text = Settings.Get(Of String)("NeoLInviteCode")
            PassInviteCode.Password = TextInviteCode.Text

            Dim VoiceMode As Integer = Settings.Get(Of Integer)("NeoLVoiceMode")
            If VoiceMode = 1 Then
                RadioVoiceVad.Checked = True
                Voice.TransmitMode = VoiceTransmitMode.VoiceActivation
            Else
                RadioVoicePtt.Checked = True
                Voice.TransmitMode = VoiceTransmitMode.PushToTalk
            End If

            CheckPttHotkey.Checked = Settings.Get(Of Boolean)("NeoLPttHotkeyEnabled")
            CheckOverlay.Checked = Settings.Get(Of Boolean)("NeoLOverlayEnabled")
            CheckVoiceMute.Checked = Voice.IsMuted
            UpdateKeyLabels()
            UpdatePttControlsEnabled()
        Catch ex As Exception
            Logger.Warn(ex, "读取森域长物设置失败")
        Finally
            IsInitializing = False
        End Try
    End Sub

#Region "整合包同步"

    Private Sub RefreshTargetDirLabel()
        Dim Dir As String = GetNeoLInstanceFolder()
        LabPackDir.Text = If(IsPackInstalled(), Dir, Dir & "（尚未安装，同步时自动安装）")
        LabPackDir.ToolTip = Dir
    End Sub

    Private Async Function RefreshManifestAsync() As Task
        If IsManifestRefreshing Then Return
        IsManifestRefreshing = True
        Try
            BtnPackRefresh.IsEnabled = False
            LabPackVersion.Text = "正在获取..."
            LabPackStatus.Text = "正在获取整合包清单..."
            ModNeoL.EnsureMigrationSwitchAtLoaded()
            Dim Manifest As PackManifest = Await PackSyncer.FetchManifestAsync()
            ApplyManifestInfo(Manifest)
        Catch ex As Exception
            Logger.Warn(ex, "刷新整合包清单失败")
            LabPackVersion.Text = "获取失败（可离线启动）"
            LabPackStatus.Text = "获取清单失败，已保留本地版本（可离线启动）"
        Finally
            IsManifestRefreshing = False
            BtnPackRefresh.IsEnabled = Not IsSyncRunning
        End Try
    End Function

    Private Sub ApplyManifestInfo(Manifest As PackManifest)
        Dim LocalState As PackLocalState = PackSyncer.LoadLocalState(GetNeoLInstanceFolder())
        Dim LocalVerText As String = If(String.IsNullOrWhiteSpace(LocalState.PackVersion), "未同步", "v" & LocalState.PackVersion)

        If Manifest Is Nothing Then
            LabPackVersion.Text = $"远端不可达（本地：{LocalVerText}）"
            LabPackStatus.Text = $"获取清单失败，已保留本地版本（本地：{LocalVerText}，可离线启动）"
            Return
        End If

        LabPackVersion.Text = $"v{Manifest.PackVersion}（本地：{LocalVerText}）"
        '刷新成功后必须更新状态文字，否则会一直停在 FetchManifestAsync 上报的“正在获取整合包清单...”
        LabPackStatus.Text = $"清单已刷新：远端 v{Manifest.PackVersion}，本地 {LocalVerText}"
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

        IsSyncRunning = True
        BtnPackSync.IsEnabled = False
        BtnPackRefresh.IsEnabled = False
        BtnPackSync.Text = "同步中..."
        SetPackProgress(0)

        Try
            '一键同步：装 Minecraft + Fabric「森域长物」实例 + 模组 + 服务器预置 + 设为选中版本
            Dim LastStatus As String = ""
            Dim Ok As Boolean = Await SyncAllAsync(
                Sub(Text, Ratio)
                    LastStatus = Text
                    RunInUi(Sub()
                                LabPackStatus.Text = Text
                                If Ratio >= 0 Then SetPackProgress(Ratio)
                            End Sub)
                End Sub)
            RefreshTargetDirLabel()
            Await RefreshManifestAsync()
            If LastStatus <> "" Then LabPackStatus.Text = LastStatus
            If Ok Then
                SetPackProgress(1)
                Hint("森域长物同步完成，已设为当前选中版本", HintType.Green)
            Else
                Hint("同步未完成，详见状态文字", HintType.Red)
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
        PassInviteCode.Password = TextInviteCode.Text
        Settings.Set("NeoLInviteCode", TextInviteCode.Text.Trim())
    End Sub

    Private Sub PassInviteCode_PasswordChanged(sender As Object, e As RoutedEventArgs) Handles PassInviteCode.PasswordChanged
        If IsInitializing Then Return
        TextInviteCode.Text = PassInviteCode.Password
        Settings.Set("NeoLInviteCode", PassInviteCode.Password.Trim())
    End Sub

    ''' <summary>管理员码默认圆点遮罩，点显示/隐藏切换明文。</summary>
    Private Sub BtnToggleInviteCode_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnToggleInviteCode.Click
        If PassInviteCode.Visibility = Visibility.Visible Then
            TextInviteCode.Text = PassInviteCode.Password
            PassInviteCode.Visibility = Visibility.Collapsed
            TextInviteCode.Visibility = Visibility.Visible
            BtnToggleInviteCode.Text = "隐藏"
        Else
            PassInviteCode.Password = TextInviteCode.Text
            TextInviteCode.Visibility = Visibility.Collapsed
            PassInviteCode.Visibility = Visibility.Visible
            BtnToggleInviteCode.Text = "显示"
        End If
    End Sub

    Private Function GetInviteCode() As String
        Return If(PassInviteCode.Visibility = Visibility.Visible, PassInviteCode.Password, TextInviteCode.Text).Trim()
    End Function

    Private Async Sub BtnVoiceConnect_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnVoiceConnect.Click
        If IsVoiceBusy Then Return

        '已连接或重连中则断开
        If Voice.State <> VoiceConnectionState.Disconnected Then
            Voice.Disconnect()
            UpdateVoiceButtonState(VoiceConnectionState.Disconnected)
            UpdateSelfSpeakingUi(False)
            Return
        End If

        '免码直连：管理员码可选填，名字取当前游戏账号名
        Dim Code As String = GetInviteCode()
        Dim GameName As String = McLoginName()
        If String.IsNullOrWhiteSpace(GameName) AndAlso String.IsNullOrEmpty(Code) Then
            Hint("请先在启动页设置游戏账号名", HintType.Red)
            Return
        End If
        Settings.Set("NeoLInviteCode", Code)

        IsVoiceBusy = True
        BtnVoiceConnect.IsEnabled = False
        LabVoiceStatus.Text = If(String.IsNullOrEmpty(Code), "正在连接语音...", "正在验证管理员码...")

        Try
            ModNeoL.EnsureMigrationSwitchAtLoaded()
            Dim VerifyResult As InviteVerifyResult = Await InviteVerifier.VerifyAsync(Code, GameName)
            If Not VerifyResult.Ok Then
                LabVoiceStatus.Text = VerifyResult.ErrorMessage
                Hint(VerifyResult.ErrorMessage, HintType.Red)
                Return
            End If

            LabVoiceStatus.Text = $"身份已确认（{VerifyResult.Name}{If(VerifyResult.Admin, " · Root", "")}），正在连接语音频道..."
            Voice.Connect(VerifyResult.MumbleHost, VerifyResult.MumblePort, VerifyResult.Name, "", VerifyResult.Admin, VerifyResult.MumbleFallbackHost, VerifyResult.MumbleFallbackPort)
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
        ModNeoLOverlay.ApplyHotkeyState()
    End Sub

    Private Sub UpdateKeyLabels()
        LabPttKey.Text = PttKeyName
        LabMuteKey.Text = MuteKeyName
        RadioVoicePtt.Text = $"按键说话（{PttKeyName}）"
        BtnPttHold.Text = $"按住说话（{PttKeyName} / 鼠标）"
    End Sub

    ''' <summary>悬浮窗/快捷键等其他入口改了静音/模式/绑定时，同步本页控件。</summary>
    Private Sub SyncVoiceUiFromSharedState()
        RunInUi(Sub()
                    IsInitializing = True
                    Try
                        CheckVoiceMute.Checked = Voice.IsMuted
                        If Voice.TransmitMode = VoiceTransmitMode.VoiceActivation Then
                            RadioVoiceVad.Checked = True
                        Else
                            RadioVoicePtt.Checked = True
                        End If
                        UpdateKeyLabels()
                        UpdatePttControlsEnabled()
                        UpdateSelfSpeakingUi(Voice.IsLocalSpeaking)
                        UpdateVoiceButtonState(Voice.State)
                    Finally
                        IsInitializing = False
                    End Try
                End Sub)
    End Sub

    Private Sub BtnPttKeyChange_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnPttKeyChange.Click
        StartKeyCapture("NeoLPttKey", LabPttKey, BtnPttKeyChange, "说话键")
    End Sub

    Private Sub BtnMuteKeyChange_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnMuteKeyChange.Click
        StartKeyCapture("NeoLMuteKey", LabMuteKey, BtnMuteKeyChange, "静音键")
    End Sub

    Private Sub StartKeyCapture(SettingKey As String, Label As TextBlock, Button As MyButton, DisplayName As String)
        Button.Text = "请按任意键…"
        Button.IsEnabled = False
        Hint($"请按下要绑定的{DisplayName}（键盘任意键或鼠标侧键，Esc 取消）", HintType.Blue)
        CaptureNextKey(Sub(Code)
                           Button.Text = "修改"
                           Button.IsEnabled = True
                           If Code < 0 Then
                               Hint("已取消改绑", HintType.Blue)
                               Return
                           End If
                           Settings.Set(SettingKey, Code)
                           UpdateKeyLabels()
                           RefreshOverlay()
                           If GlobalInputHook.IsCommonGameKey(Code) Then
                               Hint($"{DisplayName}已绑为 {GlobalInputHook.Describe(Code)}，注意这是游戏常用键，可能会与游戏操作冲突", HintType.Red)
                           Else
                               Hint($"{DisplayName}已绑为 {GlobalInputHook.Describe(Code)}", HintType.Green)
                           End If
                       End Sub)
    End Sub

    Private Sub CheckOverlay_Change(sender As Object, user As Boolean) Handles CheckOverlay.Change
        If IsInitializing Then Return
        Settings.Set("NeoLOverlayEnabled", CheckOverlay.Checked)
        RefreshOverlay()
    End Sub

    Private Sub BtnOverlayReset_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnOverlayReset.Click
        ResetOverlayPosition()
        Hint("悬浮窗位置已重置到屏幕右上角", HintType.Green)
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
        SyncVoiceUiFromSharedState()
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
            If Member.IsAdmin Then DisplayName &= " · Root"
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
    ''' 程序退出时释放全局键盘钩子与语音连接（语音为全启动器唯一实例，仅退出时释放）。
    ''' </summary>
    Public Sub Cleanup()
        Try
            Voice.Dispose()
        Catch
        End Try
    End Sub

End Class
