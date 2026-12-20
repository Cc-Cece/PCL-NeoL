Imports System.Runtime.InteropServices
Imports System.Windows.Interop
Imports System.Windows.Media.Animation
Imports System.Windows.Shapes
Imports NeoLCore

''' <summary>
''' 森域长物语音悬浮窗 + 可改绑全局快捷键。
''' 悬浮窗三形态逐级展开：胶囊（麦克风+人数/说话者）→ 悬停图标按钮排 → 成员卡。
''' 与主页语音卡、森域长物设置页共用 ModNeoL.Voice 唯一实例，状态实时同步。
''' </summary>
Public Module ModNeoLOverlay

#Region "快捷键管理"

    Private ReadOnly InputHook As New GlobalInputHook()
    Private ReadOnly KeysDown As New HashSet(Of Integer)
    Private IsInitialized As Boolean = False
    Private CaptureCallback As Action(Of Integer) = Nothing

    ''' <summary>静音/模式/绑定变化时通知设置页等界面同步。</summary>
    Public Event VoiceUiSync()

    Public ReadOnly Property PttKey As Integer
        Get
            Return Settings.Get(Of Integer)("NeoLPttKey")
        End Get
    End Property

    Public ReadOnly Property MuteKey As Integer
        Get
            Return Settings.Get(Of Integer)("NeoLMuteKey")
        End Get
    End Property

    Public ReadOnly Property PttKeyName As String
        Get
            Return GlobalInputHook.Describe(PttKey)
        End Get
    End Property

    Public ReadOnly Property MuteKeyName As String
        Get
            Return GlobalInputHook.Describe(MuteKey)
        End Get
    End Property

    ''' <summary>初始化快捷键钩子与悬浮窗（幂等，主窗口加载与设置页加载都会调用）。</summary>
    Public Sub InitVoiceOverlayAndHotkeys()
        If IsInitialized Then
            RefreshOverlay()
            Return
        End If
        IsInitialized = True
        Try
            '恢复发言模式（设置页未打开时也要生效）
            ModNeoL.Voice.TransmitMode = If(Settings.Get(Of Integer)("NeoLVoiceMode") = 1,
                                            VoiceTransmitMode.VoiceActivation, VoiceTransmitMode.PushToTalk)
            AddHandler InputHook.InputDown, AddressOf OnInputDown
            AddHandler InputHook.InputUp, AddressOf OnInputUp
            AddHandler InputHook.HookError, Sub(sender, message) RunInUi(Sub() Hint(message, HintType.Red))
            AddHandler ModNeoL.Voice.StatusChanged, AddressOf OnVoiceStatusChanged
            AddHandler ModNeoL.Voice.MembersChanged, AddressOf OnVoiceMembersChanged
            AddHandler ModNeoL.Voice.SpeakingChanged, AddressOf OnVoiceSpeakingChanged
            ApplyHotkeyState()
            RefreshOverlay()
        Catch ex As Exception
            Logger.Warn(ex, "初始化语音悬浮窗/快捷键失败")
        End Try
    End Sub

    ''' <summary>按「启用全局快捷键」设置开关钩子（说话键与静音键共用）。</summary>
    Public Sub ApplyHotkeyState()
        Try
            If Settings.Get(Of Boolean)("NeoLPttHotkeyEnabled") Then
                InputHook.Enable()
            Else
                InputHook.Disable()
                KeysDown.Clear()
                If ModNeoL.Voice.PushToTalk Then ModNeoL.Voice.PushToTalk = False
            End If
        Catch ex As Exception
            Logger.Warn(ex, "切换全局快捷键失败")
        End Try
    End Sub

    ''' <summary>捕获下一次按键/鼠标侧键作为新绑定；Esc 取消（回调 -1）。捕获期间不触发说话/静音。</summary>
    Public Sub CaptureNextKey(Callback As Action(Of Integer))
        CaptureCallback = Callback
        '捕获需要钩子在跑，即使平时禁用了全局快捷键也临时启用
        InputHook.Enable()
    End Sub

    Public Sub CancelCapture()
        CaptureCallback = Nothing
        ApplyHotkeyState()
    End Sub

    Private Sub OnInputDown(sender As Object, Code As Integer)
        Try
            If CaptureCallback IsNot Nothing Then
                Dim Callback = CaptureCallback
                CaptureCallback = Nothing
                RunInUi(Sub()
                            ApplyHotkeyState()
                            Callback(If(Code = GlobalInputHook.VkEscape, -1, Code))
                        End Sub)
                Return
            End If
            If Not KeysDown.Add(Code) Then Return '键盘连发去重
            If Code = PttKey AndAlso ModNeoL.Voice.TransmitMode = VoiceTransmitMode.PushToTalk Then
                ModNeoL.Voice.PushToTalk = True
            ElseIf Code = MuteKey Then
                ToggleMute()
            End If
        Catch ex As Exception
            Logger.Warn(ex, "处理全局快捷键按下失败")
        End Try
    End Sub

    Private Sub OnInputUp(sender As Object, Code As Integer)
        Try
            KeysDown.Remove(Code)
            If Code = PttKey AndAlso ModNeoL.Voice.PushToTalk Then
                ModNeoL.Voice.PushToTalk = False
            End If
        Catch ex As Exception
            Logger.Warn(ex, "处理全局快捷键松开失败")
        End Try
    End Sub

    ''' <summary>切换静音（悬浮窗/静音键/设置页共用），并通知各界面同步。</summary>
    Public Sub ToggleMute()
        ModNeoL.Voice.IsMuted = Not ModNeoL.Voice.IsMuted
        RunInUi(Sub()
                    RaiseEvent VoiceUiSync()
                    RefreshOverlay()
                End Sub)
    End Sub

    ''' <summary>切换按键说话/自由麦并持久化，通知各界面同步。</summary>
    Public Sub ToggleVoiceMode()
        If ModNeoL.Voice.TransmitMode = VoiceTransmitMode.PushToTalk Then
            ModNeoL.Voice.PushToTalk = False
            ModNeoL.Voice.TransmitMode = VoiceTransmitMode.VoiceActivation
            Settings.Set("NeoLVoiceMode", 1)
        Else
            ModNeoL.Voice.TransmitMode = VoiceTransmitMode.PushToTalk
            Settings.Set("NeoLVoiceMode", 0)
        End If
        RunInUi(Sub()
                    RaiseEvent VoiceUiSync()
                    RefreshOverlay()
                End Sub)
    End Sub

    ''' <summary>程序退出时释放钩子与悬浮窗。</summary>
    Public Sub CleanupVoiceOverlay()
        Try
            InputHook.Dispose()
        Catch
        End Try
        Try
            If OverlayWindow IsNot Nothing Then
                OverlayWindow.Close()
                OverlayWindow = Nothing
            End If
        Catch
        End Try
    End Sub

#End Region

#Region "悬浮窗"

    Private Enum OverlayForm
        Capsule
        Tools
        Card
    End Enum

    Private OverlayWindow As Window = Nothing
    Private RootBorder As Border = Nothing
    Private CurrentForm As OverlayForm = OverlayForm.Capsule
    Private IsDragging As Boolean = False
    Private DragStart As Point
    Private WindowStart As Point
    Private DragMoved As Boolean = False
    Private LastWidth As Double = 0
    Private AnchorRight As Double = 0
    Private HoverTimer As System.Windows.Threading.DispatcherTimer = Nothing
    Private HoverOutsideSince As DateTime? = Nothing

    Private ReadOnly BrushBg As New SolidColorBrush(Color.FromArgb(&HD8, &H12, &H18, &H20))
    Private ReadOnly BrushBgCard As New SolidColorBrush(Color.FromArgb(&HF2, &H14, &H1A, &H22))
    Private ReadOnly BrushBorder As New SolidColorBrush(Color.FromArgb(&H2E, &HFF, &HFF, &HFF))
    Private ReadOnly BrushText As New SolidColorBrush(Color.FromRgb(&HEE, &HF4, &HF8))
    Private ReadOnly BrushSubText As New SolidColorBrush(Color.FromRgb(&H9F, &HB4, &HC2))
    Private ReadOnly BrushGreen As New SolidColorBrush(Color.FromRgb(&H57, &HD9, &H77))
    Private ReadOnly BrushRed As New SolidColorBrush(Color.FromRgb(&HFF, &H6B, &H6B))
    Private ReadOnly BrushGold As New SolidColorBrush(Color.FromRgb(&HF5, &HC5, &H42))

    Private Const IconMic As String = "M12,2 a3,3 0 0 1 3,3 v6 a3,3 0 0 1 -6,0 V5 a3,3 0 0 1 3,-3 M5,10 a7,7 0 0 0 14,0 M12,19 v3"
    Private Const IconMode As String = "M4,10 V14 M8,7 V17 M12,4 V20 M16,7 V17 M20,10 V14"
    Private Const IconMembers As String = "M4,4 h16 v16 h-16 z M4,9 h16 M9,20 V9"
    Private Const IconExpand As String = "M15,3 h6 v6 M21,3 L14,10 M9,21 H3 v-6 M3,21 l7,-7"
    Private Const IconFold As String = "M8,3 v5 H3 M16,3 v5 h5 M8,21 v-5 H3 M16,21 v-5 h5"
    Private Const IconDisconnect As String = "M6,6 L18,18 M18,6 L6,18"

    Private Sub OnVoiceStatusChanged(sender As Object, e As VoiceStatusEventArgs)
        RunInUi(Sub() RefreshOverlay())
    End Sub

    Private Sub OnVoiceMembersChanged(sender As Object, members As IReadOnlyList(Of VoiceMemberInfo))
        RunInUi(Sub() RefreshOverlay())
    End Sub

    Private Sub OnVoiceSpeakingChanged(sender As Object, e As VoiceSpeakingEventArgs)
        RunInUi(Sub() RefreshOverlay())
    End Sub

    ''' <summary>按连接状态与设置决定悬浮窗显隐并重绘当前形态。</summary>
    Public Sub RefreshOverlay()
        Try
            Dim ShouldShow As Boolean = Settings.Get(Of Boolean)("NeoLOverlayEnabled") AndAlso
                (ModNeoL.Voice.State = VoiceConnectionState.Connected OrElse
                 ModNeoL.Voice.State = VoiceConnectionState.Reconnecting)
            If Not ShouldShow Then
                If HoverTimer IsNot Nothing Then HoverTimer.Stop()
                HoverOutsideSince = Nothing
                If OverlayWindow IsNot Nothing AndAlso OverlayWindow.IsVisible Then OverlayWindow.Hide()
                CurrentForm = OverlayForm.Capsule
                Return
            End If
            EnsureOverlayWindow()
            RenderOverlay()
            If Not OverlayWindow.IsVisible Then
                OverlayWindow.Show()
                PositionOverlayIfNeeded()
            End If
            If HoverTimer IsNot Nothing AndAlso Not HoverTimer.IsEnabled Then HoverTimer.Start()
        Catch ex As Exception
            Logger.Warn(ex, "刷新语音悬浮窗失败")
        End Try
    End Sub

    ''' <summary>重置悬浮窗位置到屏幕右上角。</summary>
    Public Sub ResetOverlayPosition()
        Settings.Set("NeoLOverlayLeft", -10000)
        Settings.Set("NeoLOverlayTop", -10000)
        If OverlayWindow IsNot Nothing AndAlso OverlayWindow.IsVisible Then PositionOverlayIfNeeded(True)
    End Sub

    Private Sub EnsureOverlayWindow()
        If OverlayWindow IsNot Nothing Then Return
        RootBorder = New Border With {.Background = BrushBg, .BorderBrush = BrushBorder, .BorderThickness = New Thickness(1),
                                      .SnapsToDevicePixels = True}
        '四周留 10px 透明边距：圆角/边框不贴窗口边缘，DPI 取整时不被截断；同时扩大悬停判定区做缓冲
        Dim Host As New Grid With {.Background = Brushes.Transparent}
        RootBorder.Margin = New Thickness(10)
        Host.Children.Add(RootBorder)
        OverlayWindow = New Window With {
            .WindowStyle = WindowStyle.None,
            .AllowsTransparency = True,
            .Background = Brushes.Transparent,
            .Topmost = True,
            .ShowInTaskbar = False,
            .ShowActivated = False,
            .ResizeMode = ResizeMode.NoResize,
            .SizeToContent = SizeToContent.WidthAndHeight,
            .UseLayoutRounding = True,
            .Content = Host,
            .Title = "森域长物语音"
        }
        AddHandler OverlayWindow.SourceInitialized, AddressOf OnOverlaySourceInitialized
        AddHandler OverlayWindow.MouseLeftButtonDown, AddressOf OnOverlayMouseDown
        AddHandler OverlayWindow.MouseMove, AddressOf OnOverlayMouseMove
        AddHandler OverlayWindow.MouseLeftButtonUp, AddressOf OnOverlayMouseUp
        AddHandler OverlayWindow.SizeChanged, AddressOf OnOverlaySizeChanged
        '悬停展开/收回不用 MouseEnter/Leave 事件（内容替换与尺寸变化会合成假 Leave 导致狂跳），
        '改鼠标位置轮询 + 离开后延迟 300ms 收回防抖
        HoverTimer = New System.Windows.Threading.DispatcherTimer With {.Interval = TimeSpan.FromMilliseconds(50)}
        AddHandler HoverTimer.Tick, AddressOf OnHoverTick
    End Sub

    <StructLayout(LayoutKind.Sequential)>
    Private Structure NativePoint
        Public X As Integer
        Public Y As Integer
    End Structure

    <DllImport("user32.dll")>
    Private Function GetCursorPos(ByRef Point As NativePoint) As Boolean
    End Function

    Private Sub OnHoverTick(sender As Object, e As EventArgs)
        Try
            If OverlayWindow Is Nothing OrElse Not OverlayWindow.IsVisible OrElse IsDragging Then Return
            If CurrentForm = OverlayForm.Card Then Return '成员卡只靠收起/断开按钮退出，不自动收回
            Dim Cursor As NativePoint
            If Not GetCursorPos(Cursor) Then Return
            Dim Pos As Point = OverlayWindow.PointFromScreen(New Point(Cursor.X, Cursor.Y))
            Dim Inside As Boolean = Pos.X >= 0 AndAlso Pos.Y >= 0 AndAlso
                                    Pos.X <= OverlayWindow.ActualWidth AndAlso Pos.Y <= OverlayWindow.ActualHeight
            If Inside Then
                HoverOutsideSince = Nothing
                If CurrentForm = OverlayForm.Capsule Then
                    CurrentForm = OverlayForm.Tools
                    RenderOverlay()
                End If
            ElseIf CurrentForm = OverlayForm.Tools Then
                If HoverOutsideSince Is Nothing Then
                    HoverOutsideSince = DateTime.UtcNow
                ElseIf (DateTime.UtcNow - HoverOutsideSince.Value).TotalMilliseconds >= 300 Then
                    HoverOutsideSince = Nothing
                    CurrentForm = OverlayForm.Capsule
                    RenderOverlay()
                End If
            End If
        Catch ex As Exception
            Logger.Warn(ex, "悬浮窗悬停轮询失败")
        End Try
    End Sub

    Private Sub OnOverlaySourceInitialized(sender As Object, e As EventArgs)
        'WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW：不抢游戏焦点、不进任务栏/Alt-Tab
        Try
            Dim Hwnd As IntPtr = New WindowInteropHelper(OverlayWindow).Handle
            Dim ExStyle As Integer = GetWindowLong(Hwnd, GwlExStyle)
            SetWindowLong(Hwnd, GwlExStyle, ExStyle Or WsExNoActivate Or WsExToolWindow)
        Catch ex As Exception
            Logger.Warn(ex, "设置悬浮窗不抢焦点样式失败")
        End Try
    End Sub

    Private Const GwlExStyle As Integer = -20
    Private Const WsExToolWindow As Integer = &H80
    Private Const WsExNoActivate As Integer = &H8000000

    <DllImport("user32.dll", SetLastError:=True)>
    Private Function GetWindowLong(Hwnd As IntPtr, Index As Integer) As Integer
    End Function

    <DllImport("user32.dll", SetLastError:=True)>
    Private Function SetWindowLong(Hwnd As IntPtr, Index As Integer, NewLong As Integer) As Integer
    End Function

    Private Sub PositionOverlayIfNeeded(Optional Force As Boolean = False)
        If OverlayWindow Is Nothing Then Return
        Dim SavedLeft As Integer = Settings.Get(Of Integer)("NeoLOverlayLeft")
        Dim SavedTop As Integer = Settings.Get(Of Integer)("NeoLOverlayTop")
        Dim Area As Rect = SystemParameters.WorkArea
        If Force OrElse SavedLeft <= -10000 OrElse SavedTop <= -10000 Then
            '窗口含 10px 透明边距，可见胶囊右/上距工作区边缘约 16px
            OverlayWindow.Left = Area.Right - Math.Max(OverlayWindow.ActualWidth, 120) - 6
            OverlayWindow.Top = Area.Top + 6
        Else
            OverlayWindow.Left = SavedLeft
            OverlayWindow.Top = SavedTop
        End If
        ClampOverlayToWorkArea()
        LastWidth = OverlayWindow.ActualWidth
        AnchorRight = OverlayWindow.Left + OverlayWindow.ActualWidth
    End Sub

    Private Sub ClampOverlayToWorkArea()
        If OverlayWindow Is Nothing Then Return
        Dim Area As Rect = SystemParameters.WorkArea
        Dim W As Double = Math.Max(OverlayWindow.ActualWidth, 60)
        Dim H As Double = Math.Max(OverlayWindow.ActualHeight, 36)
        OverlayWindow.Left = Math.Max(Area.Left, Math.Min(OverlayWindow.Left, Area.Right - W))
        OverlayWindow.Top = Math.Max(Area.Top, Math.Min(OverlayWindow.Top, Area.Bottom - H))
    End Sub

    Private Sub OnOverlaySizeChanged(sender As Object, e As SizeChangedEventArgs)
        '形态切换/内容变宽时右边缘锚点固定、向左生长，鼠标相对位置不跳出窗外
        If IsDragging OrElse LastWidth <= 0 OrElse AnchorRight <= 0 Then
            LastWidth = e.NewSize.Width
            AnchorRight = OverlayWindow.Left + e.NewSize.Width
            Return
        End If
        LastWidth = e.NewSize.Width
        OverlayWindow.Left = AnchorRight - e.NewSize.Width
        ClampOverlayToWorkArea()
        AnchorRight = OverlayWindow.Left + e.NewSize.Width
    End Sub

    Private Sub OnOverlayMouseDown(sender As Object, e As MouseButtonEventArgs)
        '点在工具按钮上时不启动拖动、不 CaptureMouse：
        '窗口一旦捕获鼠标，MouseLeftButtonUp 只发给窗口，按钮永远收不到点击（1.2.1 点击无反应根因）
        If IsToolButtonSource(e.OriginalSource) Then Return
        IsDragging = True
        DragMoved = False
        DragStart = e.GetPosition(Nothing)
        '用屏幕坐标拖动，避免窗口移动时坐标系漂移
        DragStart = OverlayWindow.PointToScreen(e.GetPosition(OverlayWindow))
        WindowStart = New Point(OverlayWindow.Left, OverlayWindow.Top)
        OverlayWindow.CaptureMouse()
    End Sub

    Private Sub OnOverlayMouseMove(sender As Object, e As MouseEventArgs)
        If Not IsDragging OrElse e.LeftButton <> MouseButtonState.Pressed Then Return
        Dim Now As Point = OverlayWindow.PointToScreen(e.GetPosition(OverlayWindow))
        Dim Dx As Double = Now.X - DragStart.X
        Dim Dy As Double = Now.Y - DragStart.Y
        If Math.Abs(Dx) + Math.Abs(Dy) > 4 Then DragMoved = True
        If DragMoved Then
            OverlayWindow.Left = WindowStart.X + Dx
            OverlayWindow.Top = WindowStart.Y + Dy
        End If
    End Sub

    Private Sub OnOverlayMouseUp(sender As Object, e As MouseButtonEventArgs)
        If Not IsDragging Then Return
        IsDragging = False
        OverlayWindow.ReleaseMouseCapture()
        If DragMoved Then
            ClampOverlayToWorkArea()
            Settings.Set("NeoLOverlayLeft", CInt(Math.Round(OverlayWindow.Left)))
            Settings.Set("NeoLOverlayTop", CInt(Math.Round(OverlayWindow.Top)))
            LastWidth = OverlayWindow.ActualWidth
            AnchorRight = OverlayWindow.Left + OverlayWindow.ActualWidth
        End If
    End Sub

    ''' <summary>判断事件源是否位于工具按钮内（沿视觉树向上找 Tag 标记）。</summary>
    Private Function IsToolButtonSource(Source As Object) As Boolean
        Dim Current As DependencyObject = TryCast(Source, DependencyObject)
        While Current IsNot Nothing
            Dim El As FrameworkElement = TryCast(Current, FrameworkElement)
            If El IsNot Nothing AndAlso CStr(El.Tag) = "NeoLToolButton" Then Return True
            Current = VisualTreeHelper.GetParent(Current)
        End While
        Return False
    End Function

    Private Function MakeIcon(Data As String, Color As Brush, Optional Size As Double = 17) As Path
        Return New Path With {
            .Data = Geometry.Parse(Data),
            .Stroke = Color,
            .StrokeThickness = 2,
            .StrokeStartLineCap = PenLineCap.Round,
            .StrokeEndLineCap = PenLineCap.Round,
            .Fill = Brushes.Transparent,
            .Width = Size,
            .Height = Size,
            .Stretch = Stretch.Uniform,
            .VerticalAlignment = VerticalAlignment.Center
        }
    End Function

    Private Function MakeToolButton(Data As String, Tip As String, Color As Brush, OnClick As Action) As Border
        Dim Scale As New ScaleTransform(1, 1)
        Dim Btn As New Border With {
            .Padding = New Thickness(6),
            .CornerRadius = New CornerRadius(8),
            .Background = Brushes.Transparent,
            .Cursor = Cursors.Hand,
            .ToolTip = Tip,
            .Tag = "NeoLToolButton",
            .RenderTransform = Scale,
            .RenderTransformOrigin = New Point(0.5, 0.5),
            .Child = MakeIcon(Data, Color, 20)
        }
        AddHandler Btn.MouseEnter, Sub()
                                       Btn.Background = New SolidColorBrush(System.Windows.Media.Color.FromArgb(&H2E, &HFF, &HFF, &HFF))
                                       AnimateScale(Scale, 1.15, 120)
                                   End Sub
        AddHandler Btn.MouseLeave, Sub()
                                       Btn.Background = Brushes.Transparent
                                       AnimateScale(Scale, 1.0, 120)
                                   End Sub
        AddHandler Btn.MouseLeftButtonDown, Sub(sender, e)
                                                e.Handled = True '阻止冒泡到窗口拖动逻辑
                                                AnimateScale(Scale, 0.88, 70)
                                            End Sub
        AddHandler Btn.MouseLeftButtonUp, Sub(sender, e)
                                              e.Handled = True
                                              AnimateScale(Scale, 1.15, 120)
                                              OnClick()
                                          End Sub
        Return Btn
    End Function

    Private LastRenderedForm As OverlayForm? = Nothing

    ''' <summary>缩放动效（按钮悬停放大/按下回弹、形态展开）。</summary>
    Private Sub AnimateScale(Scale As ScaleTransform, Target As Double, Milliseconds As Integer)
        Dim Anim As New DoubleAnimation(Target, TimeSpan.FromMilliseconds(Milliseconds)) With {
            .EasingFunction = New QuadraticEase With {.EasingMode = EasingMode.EaseOut}}
        Scale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim)
        Scale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim)
    End Sub

    ''' <summary>形态切换动效：淡入 + 自右向左轻移展开（右边缘锚定，命中区稳定不狂跳）。同形态刷新不重播。</summary>
    Private Sub AnimateFormEnter(Form As OverlayForm)
        If LastRenderedForm.HasValue AndAlso LastRenderedForm.Value = Form Then Return
        Dim IsCard As Boolean = (Form = OverlayForm.Card)
        Dim Move As New TranslateTransform(If(IsCard, 0, 14), If(IsCard, 8, 0))
        Dim Scale As New ScaleTransform(If(IsCard, 0.94, 0.96), If(IsCard, 0.94, 1))
        Dim Group As New TransformGroup()
        Group.Children.Add(Scale)
        Group.Children.Add(Move)
        RootBorder.RenderTransform = Group
        RootBorder.RenderTransformOrigin = New Point(1, 0.5)
        Dim Ease As New QuadraticEase With {.EasingMode = EasingMode.EaseOut}
        Dim Dur As TimeSpan = TimeSpan.FromMilliseconds(If(IsCard, 220, 180))
        RootBorder.BeginAnimation(UIElement.OpacityProperty,
            New DoubleAnimation(0.35, 1, Dur) With {.EasingFunction = Ease})
        Move.BeginAnimation(TranslateTransform.XProperty,
            New DoubleAnimation(0, Dur) With {.EasingFunction = Ease})
        Move.BeginAnimation(TranslateTransform.YProperty,
            New DoubleAnimation(0, Dur) With {.EasingFunction = Ease})
        Scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            New DoubleAnimation(1, Dur) With {.EasingFunction = Ease})
        Scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            New DoubleAnimation(1, Dur) With {.EasingFunction = Ease})
    End Sub

    ''' <summary>边框颜色过渡（静音红/说话绿/常态之间平滑切换）。</summary>
    Private Sub AnimateBorderColor(Target As SolidColorBrush)
        Dim Current As SolidColorBrush = TryCast(RootBorder.BorderBrush, SolidColorBrush)
        Dim FromColor As Color = If(Current Is Nothing, Target.Color, Current.Color)
        If FromColor = Target.Color Then
            RootBorder.BorderBrush = Target
            Return
        End If
        Dim AnimBrush As New SolidColorBrush(FromColor)
        RootBorder.BorderBrush = AnimBrush
        AnimBrush.BeginAnimation(SolidColorBrush.ColorProperty,
            New ColorAnimation(Target.Color, TimeSpan.FromMilliseconds(220)))
    End Sub

    Private Sub RenderOverlay()
        If OverlayWindow Is Nothing OrElse RootBorder Is Nothing Then Return
        Select Case CurrentForm
            Case OverlayForm.Capsule
                '半径精确等于高度一半（40/2）；999 远超半高会被 WPF 截断成不对称圆角
                RootBorder.CornerRadius = New CornerRadius(20)
                RootBorder.Background = BrushBg
                RootBorder.Child = BuildCapsule()
            Case OverlayForm.Tools
                RootBorder.CornerRadius = New CornerRadius(20)
                RootBorder.Background = BrushBg
                RootBorder.Child = BuildTools()
            Case OverlayForm.Card
                RootBorder.CornerRadius = New CornerRadius(16)
                RootBorder.Background = BrushBgCard
                RootBorder.Child = BuildCard()
        End Select
        AnimateFormEnter(CurrentForm)
        LastRenderedForm = CurrentForm
    End Sub

    Private Function BuildCapsule() As FrameworkElement
        Dim Members = ModNeoL.Voice.GetMembersSnapshot()
        Dim Speaking = Members.Where(Function(m) m.IsSpeaking).ToList()
        Dim SelfSpeaking As Boolean = Speaking.Any(Function(m) m.IsSelf)
        Dim MicColor As Brush = If(ModNeoL.Voice.IsMuted, BrushRed, If(SelfSpeaking, BrushGreen, BrushText))

        Dim Panel As New StackPanel With {.Orientation = Orientation.Horizontal, .Height = 38, .Margin = New Thickness(14, 0, 16, 0)}
        Panel.Children.Add(MakeIcon(IconMic, MicColor))
        Panel.Children.Add(MakeModeBadge())

        If Speaking.Count > 0 Then
            '头像叠放最多 3 个（说话者优先，自己也在内）
            Dim Avas As New StackPanel With {.Orientation = Orientation.Horizontal, .Margin = New Thickness(7, 0, 0, 0), .VerticalAlignment = VerticalAlignment.Center}
            Dim First As Boolean = True
            For Each Member In Speaking.Take(3)
                Dim Ava = MakeAvatar(Member.Name, 24, False)
                If Not First Then Ava.Margin = New Thickness(-9, 0, 0, 0)
                First = False
                Avas.Children.Add(Ava)
            Next
            Panel.Children.Add(Avas)

            Dim WhoText As String
            If Speaking.Count = 1 AndAlso SelfSpeaking Then
                WhoText = "你正在说话"
            Else
                '名字最多两个，取最短的两个；超过两人加「等 N 人」
                Dim Shortest = Speaking.OrderBy(Function(m) m.Name.Length).Take(2).Select(Function(m) m.Name).ToList()
                WhoText = String.Join("、", Shortest)
                If Speaking.Count > 2 Then WhoText &= $" 等 {Speaking.Count} 人"
                WhoText &= "正在说话"
            End If
            Panel.Children.Add(New TextBlock With {
                .Text = WhoText, .Foreground = BrushText, .FontSize = 13,
                .VerticalAlignment = VerticalAlignment.Center, .Margin = New Thickness(7, 0, 0, 0)})
        End If

        Panel.Children.Add(New TextBlock With {
            .Text = Members.Count.ToString(), .Foreground = BrushText, .FontSize = 13, .FontWeight = FontWeights.Bold,
            .VerticalAlignment = VerticalAlignment.Center, .Margin = New Thickness(7, 0, 0, 0)})

        If ModNeoL.Voice.IsMuted Then
            AnimateBorderColor(BrushRed)
        ElseIf Speaking.Count > 0 Then
            AnimateBorderColor(BrushGreen)
        Else
            AnimateBorderColor(BrushBorder)
        End If

        Return Panel
    End Function

    Private LastModeRendered As VoiceTransmitMode? = Nothing

    ''' <summary>胶囊模式小角标：按键说话显示说话键（如 Alt），自由麦显示「自由」；切换时弹跳反馈。不显著加宽胶囊。</summary>
    Private Function MakeModeBadge() As Border
        Dim IsPtt As Boolean = (ModNeoL.Voice.TransmitMode = VoiceTransmitMode.PushToTalk)
        Dim Badge As New Border With {
            .CornerRadius = New CornerRadius(6),
            .Background = New SolidColorBrush(Color.FromArgb(&H33, &HFF, &HFF, &HFF)),
            .Padding = New Thickness(5, 1, 5, 2),
            .Margin = New Thickness(6, 0, 0, 0),
            .VerticalAlignment = VerticalAlignment.Center,
            .ToolTip = If(IsPtt, $"按键说话（按住 {PttKeyName}）", "自由麦（语音激活）"),
            .Child = New TextBlock With {
                .Text = If(IsPtt, PttKeyName, "自由"),
                .Foreground = If(IsPtt, BrushSubText, BrushGreen),
                .FontSize = 9, .FontWeight = FontWeights.Bold,
                .VerticalAlignment = VerticalAlignment.Center}}
        If LastModeRendered.HasValue AndAlso LastModeRendered.Value <> ModNeoL.Voice.TransmitMode Then
            '模式刚切换：角标弹跳一下提示变化
            Dim Pop As New ScaleTransform(0.6, 0.6)
            Badge.RenderTransform = Pop
            Badge.RenderTransformOrigin = New Point(0.5, 0.5)
            Dim Frames As New DoubleAnimationUsingKeyFrames()
            Frames.KeyFrames.Add(New EasingDoubleKeyFrame(1.25, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140))))
            Frames.KeyFrames.Add(New EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260))))
            Pop.BeginAnimation(ScaleTransform.ScaleXProperty, Frames)
            Pop.BeginAnimation(ScaleTransform.ScaleYProperty, Frames)
        End If
        LastModeRendered = ModNeoL.Voice.TransmitMode
        Return Badge
    End Function

    Private Function BuildTools() As FrameworkElement
        Dim Panel As New StackPanel With {.Orientation = Orientation.Horizontal, .Height = 38, .Margin = New Thickness(12, 0, 12, 0)}
        Dim MuteTip As String = If(ModNeoL.Voice.IsMuted, $"取消静音（{MuteKeyName}）", $"静音（{MuteKeyName}）")
        Dim ModeTip As String = If(ModNeoL.Voice.TransmitMode = VoiceTransmitMode.PushToTalk,
                                   $"切换为自由麦（当前按键说话 {PttKeyName}）", "切换为按键说话（当前自由麦）")
        Panel.Children.Add(MakeToolButton(IconMic, MuteTip, If(ModNeoL.Voice.IsMuted, BrushRed, BrushText), AddressOf ToggleMute))
        Panel.Children.Add(MakeToolButton(IconMode, ModeTip, BrushText, AddressOf ToggleVoiceMode))
        Panel.Children.Add(MakeToolButton(IconMembers, "成员列表", BrushText,
                                          Sub()
                                              CurrentForm = OverlayForm.Card
                                              RenderOverlay()
                                          End Sub))
        Panel.Children.Add(MakeToolButton(IconExpand, "回到启动器语音页", BrushText, AddressOf GoToLauncherVoicePage))
        For Each Child As FrameworkElement In Panel.Children
            Child.Margin = New Thickness(6, 0, 6, 0)
            Child.VerticalAlignment = VerticalAlignment.Center
        Next
        Return Panel
    End Function

    Private Function BuildCard() As FrameworkElement
        Dim Members = ModNeoL.Voice.GetMembersSnapshot()
        Dim Panel As New StackPanel With {.Margin = New Thickness(14, 12, 14, 8), .MinWidth = 230}

        Panel.Children.Add(New TextBlock With {
            .Text = $"森域长物语音 · {Members.Count} 人在线 · " &
                If(ModNeoL.Voice.TransmitMode = VoiceTransmitMode.PushToTalk, $"按键说话 {PttKeyName}", "自由麦") &
                If(ModNeoL.Voice.IsMuted, " · 已静音", ""), .Foreground = BrushSubText, .FontSize = 11,
            .HorizontalAlignment = HorizontalAlignment.Center, .Margin = New Thickness(0, 0, 0, 12)})

        Dim MemberRow As New WrapPanel With {.HorizontalAlignment = HorizontalAlignment.Center, .Margin = New Thickness(0, 0, 0, 12), .MaxWidth = 420}
        For Each Member In Members
            '名字区放宽自适应，长名字完整显示不省略；「（我）」单独小字标在名字下方，不占名字宽度
            Dim Cell As New StackPanel With {.Margin = New Thickness(8, 0, 8, 6), .MinWidth = 64}
            Dim Ava = MakeAvatar(Member.Name, 46, Member.IsSpeaking)
            Ava.HorizontalAlignment = HorizontalAlignment.Center
            Cell.Children.Add(Ava)
            Cell.Children.Add(New TextBlock With {
                .Text = Member.Name, .Foreground = BrushText, .FontSize = 11,
                .HorizontalAlignment = HorizontalAlignment.Center, .Margin = New Thickness(0, 5, 0, 0),
                .ToolTip = Member.Name})
            If Member.IsAdmin Then
                Cell.Children.Add(New TextBlock With {
                    .Text = "Root", .Foreground = BrushGold, .FontSize = 10, .FontWeight = FontWeights.Bold,
                    .HorizontalAlignment = HorizontalAlignment.Center})
            End If
            If Member.IsSelf Then
                Cell.Children.Add(New TextBlock With {
                    .Text = "（我）", .Foreground = BrushGreen, .FontSize = 10,
                    .HorizontalAlignment = HorizontalAlignment.Center})
            End If
            MemberRow.Children.Add(Cell)
        Next
        If Members.Count = 0 Then
            MemberRow.Children.Add(New TextBlock With {.Text = "暂无成员", .Foreground = BrushSubText, .FontSize = 12})
        End If
        Panel.Children.Add(MemberRow)

        Dim Tools As New StackPanel With {.Orientation = Orientation.Horizontal, .HorizontalAlignment = HorizontalAlignment.Center}
        Dim MuteTip As String = If(ModNeoL.Voice.IsMuted, $"取消静音（{MuteKeyName}）", $"静音（{MuteKeyName}）")
        Dim ModeTip As String = If(ModNeoL.Voice.TransmitMode = VoiceTransmitMode.PushToTalk,
                                   $"切换为自由麦（当前按键说话 {PttKeyName}）", "切换为按键说话（当前自由麦）")
        Tools.Children.Add(MakeToolButton(IconMic, MuteTip, If(ModNeoL.Voice.IsMuted, BrushRed, BrushText), AddressOf ToggleMute))
        Tools.Children.Add(MakeToolButton(IconMode, ModeTip, BrushText, AddressOf ToggleVoiceMode))
        Tools.Children.Add(MakeToolButton(IconFold, "收起", BrushText,
                                          Sub()
                                              CurrentForm = OverlayForm.Capsule
                                              RenderOverlay()
                                          End Sub))
        Tools.Children.Add(MakeToolButton(IconDisconnect, "断开语音", BrushRed,
                                          Sub()
                                              ModNeoL.Voice.Disconnect()
                                              RaiseEvent VoiceUiSync()
                                          End Sub))
        For Each Child As FrameworkElement In Tools.Children
            Child.Margin = New Thickness(14, 0, 14, 0)
        Next
        Panel.Children.Add(Tools)
        Return Panel
    End Function

    Private Sub GoToLauncherVoicePage()
        Try
            If FrmMain Is Nothing Then Return
            If FrmMain.WindowState = WindowState.Minimized Then FrmMain.WindowState = WindowState.Normal
            FrmMain.Show()
            FrmMain.Activate()
            FrmMain.PageChange(FormMain.PageType.Other, FormMain.PageSubType.OtherNeoL)
        Catch ex As Exception
            Logger.Warn(ex, "回到启动器语音页失败")
        End Try
    End Sub

#End Region

#Region "头像"

    Private ReadOnly AvatarCache As New Dictionary(Of String, BitmapImage)
    Private ReadOnly AvatarPending As New HashSet(Of String)

    ''' <summary>玩家头像：nmsr 接口拉取并本地缓存，失败回退首字母占位。说话中描绿边。</summary>
    Private Function MakeAvatar(Name As String, Size As Double, Speaking As Boolean) As Border
        Dim Grid As New Grid()
        Dim Initial As String = If(String.IsNullOrEmpty(Name), "?", Name.Substring(0, 1).ToUpperInvariant())
        Grid.Children.Add(New TextBlock With {
            .Text = Initial, .Foreground = BrushText, .FontWeight = FontWeights.Bold,
            .FontSize = Size * 0.45, .HorizontalAlignment = HorizontalAlignment.Center,
            .VerticalAlignment = VerticalAlignment.Center})
        Dim Img As New Image With {.Stretch = Stretch.UniformToFill}
        Grid.Children.Add(Img)

        Dim Border As New Border With {
            .Width = Size, .Height = Size,
            .CornerRadius = New CornerRadius(If(Size >= 40, 12, 6)),
            .Background = New SolidColorBrush(Color.FromRgb(&H2E, &H6D, &HA8)),
            .BorderBrush = If(Speaking, BrushGreen, BrushBg),
            .BorderThickness = New Thickness(If(Speaking, 3, 2)),
            .ClipToBounds = True,
            .Child = Grid,
            .VerticalAlignment = VerticalAlignment.Center
        }
        LoadAvatarAsync(Name, Img)
        If Speaking Then
            '说话中头像呼吸动效：轻微缩放往复
            Dim Pulse As New ScaleTransform(1, 1)
            Border.RenderTransform = Pulse
            Border.RenderTransformOrigin = New Point(0.5, 0.5)
            Dim Anim As New DoubleAnimation(1, 1.1, TimeSpan.FromMilliseconds(450)) With {
                .AutoReverse = True,
                .RepeatBehavior = RepeatBehavior.Forever,
                .EasingFunction = New SineEase With {.EasingMode = EasingMode.EaseInOut}}
            Pulse.BeginAnimation(ScaleTransform.ScaleXProperty, Anim)
            Pulse.BeginAnimation(ScaleTransform.ScaleYProperty, Anim)
        End If
        Return Border
    End Function

    Private Sub LoadAvatarAsync(Name As String, Img As Image)
        If String.IsNullOrWhiteSpace(Name) Then Return
        SyncLock AvatarCache
            If AvatarCache.ContainsKey(Name) Then
                Img.Source = AvatarCache(Name)
                Return
            End If
            If AvatarPending.Contains(Name) Then Return
            AvatarPending.Add(Name)
        End SyncLock

        Task.Run(Async Function()
                     Try
                         Dim CacheDir As String = PathTemp & "Cache\NeoLAvatars\"
                         Directory.CreateDirectory(CacheDir)
                         Dim SafeName As String = String.Join("_", Name.Split(System.IO.Path.GetInvalidFileNameChars()))
                         Dim CacheFile As String = CacheDir & SafeName & ".png"
                         If Not File.Exists(CacheFile) Then
                             Using Client As New HttpClient()
                                 Client.Timeout = TimeSpan.FromSeconds(8)
                                 Dim Bytes As Byte() = Await Client.GetByteArrayAsync("https://nmsr.nickac.dev/face/" & Uri.EscapeDataString(Name))
                                 File.WriteAllBytes(CacheFile, Bytes)
                             End Using
                         End If
                         Dim Bmp As New BitmapImage()
                         Bmp.BeginInit()
                         Bmp.CacheOption = BitmapCacheOption.OnLoad
                         Bmp.UriSource = New Uri(CacheFile)
                         Bmp.EndInit()
                         Bmp.Freeze()
                         SyncLock AvatarCache
                             AvatarCache(Name) = Bmp
                         End SyncLock
                         RunInUi(Sub() RefreshOverlay())
                     Catch ex As Exception
                         Logger.Warn(ex, $"拉取玩家头像失败：{Name}")
                     Finally
                         SyncLock AvatarPending
                             AvatarPending.Remove(Name)
                         End SyncLock
                     End Try
                     Return True
                 End Function)
    End Sub

#End Region

End Module
