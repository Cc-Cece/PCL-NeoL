Imports NeoLCore

''' <summary>
''' 森域长物整合包两预设+可选分类的选择状态。
''' 预设：full 完整版 / lite 轻量版；未手动选时按内存≥16GB 且核心≥6 自动推荐完整版。
''' 改任一可选开关即进入自定义（NeoLPackCustom 存选中的可选模组 id，逗号分隔；
''' 空串=未自定义；仅一个 "-" 表示自定义且全不选）。恢复预设=清空自定义。
''' core 组定死不可关。一级分区：模组/光影包/资源包/配置预置（配置自动跟随模组）；二级见 Sections。
''' </summary>
Public Module ModNeoLPack

    Public Const PresetFull As String = "full"
    Public Const PresetLite As String = "lite"

    '一级分区 -> 二级分类（有序），下载卡自定义区按此渲染。
    Public ReadOnly Sections As (Name As String, Groups As String())() = {
        ("模组", New String() {"scenery", "building", "decor", "extra"}),
        ("光影包", New String() {"shader-low", "shader-mid", "shader-high"}),
        ("资源包", New String() {"rp-anim", "rp-tex", "rp-ui"})
    }

    Public ReadOnly AllOptionalGroups As String() = {
        "scenery", "building", "decor", "extra",
        "shader-low", "shader-mid", "shader-high", "rp-anim", "rp-tex", "rp-ui"}

    '存量自定义用户一次性迁移：光影/资源包后加，旧自定义集合无这些 id，
    '按当前预设默认值并入一次，避免自定义用户默认全不装新内容。
    Public Sub MigrateCustomForNewContent(Manifest As PackManifest)
        Try
            If Manifest?.Files Is Nothing Then Return
            If Settings.Get(Of Boolean)("NeoLPackContentV2") Then Return
            Settings.Set("NeoLPackContentV2", True)
            If Not IsCustom() OrElse Settings.Get(Of String)("NeoLPackCustom") = "" Then Return
            Dim Ids As HashSet(Of String) = CustomIds()
            For Each Entry In Manifest.Files
                If Entry IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Entry.Id) AndAlso
                   (Entry.Group.StartsWith("shader-") OrElse Entry.Group.StartsWith("rp-")) AndAlso
                   If(EffectivePreset() = PresetFull, Entry.PresetFull, Entry.PresetLite) Then
                    Ids.Add(Entry.Id)
                End If
            Next
            Settings.Set("NeoLPackCustom", If(Ids.Count = 0, "-", String.Join(",", Ids.OrderBy(Function(I) I))))
        Catch ex As Exception
            Logger.Warn(ex, "整合包自定义选择迁移失败")
        End Try
    End Sub

    ''' <summary>按本机配置自动推荐的预设。</summary>
    Public Function AutoPreset() As String
        Try
            Dim RamGb As Double = My.Computer.Info.TotalPhysicalMemory / 1024.0 / 1024.0 / 1024.0
            If RamGb >= 15.5 AndAlso Environment.ProcessorCount >= 6 Then Return PresetFull
        Catch ex As Exception
            Logger.Warn(ex, "检测内存/核心数失败，整合包预设按轻量版推荐")
        End Try
        Return PresetLite
    End Function

    ''' <summary>手动选的预设（空=自动）。</summary>
    Public Function ManualPreset() As String
        Dim Saved As String = Settings.Get(Of String)("NeoLPackPreset")
        If Saved = PresetFull OrElse Saved = PresetLite Then Return Saved
        Return ""
    End Function

    ''' <summary>当前生效预设（手动优先）。</summary>
    Public Function EffectivePreset() As String
        Dim Manual As String = ManualPreset()
        Return If(Manual <> "", Manual, AutoPreset())
    End Function

    Public Function IsCustom() As Boolean
        Dim Mode As String = Settings.Get(Of String)("NeoLPackMode")
        If Mode = "custom" Then Return True
        If Mode = "preset" Then Return False
        '旧版兼容：无模式记录时，有自定义集合即自定义
        Return Settings.Get(Of String)("NeoLPackCustom") <> ""
    End Function

    ''' <summary>切换预设（手动记住；自定义改动保留，切回自定义时恢复）。</summary>
    Public Sub SetPreset(Preset As String)
        Settings.Set("NeoLPackPreset", Preset)
        Settings.Set("NeoLPackMode", "preset")
    End Sub

    ''' <summary>进入自定义：已有改动直接恢复；没有则以当前预设选择为起点。</summary>
    Public Sub SetCustomMode(Manifest As PackManifest)
        Settings.Set("NeoLPackMode", "custom")
        If Settings.Get(Of String)("NeoLPackCustom") = "" AndAlso Manifest?.Files IsNot Nothing Then
            Dim Ids As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            For Each Entry In Manifest.Files
                If Entry IsNot Nothing AndAlso Entry.Group <> "core" AndAlso
                   Not String.IsNullOrWhiteSpace(Entry.Id) AndAlso
                   If(EffectivePreset() = PresetFull, Entry.PresetFull, Entry.PresetLite) Then
                    Ids.Add(Entry.Id)
                End If
            Next
            Settings.Set("NeoLPackCustom", If(Ids.Count = 0, "-", String.Join(",", Ids.OrderBy(Function(I) I))))
        End If
    End Sub

    ''' <summary>恢复当前预设（一键还原，清自定义）。</summary>
    Public Sub RestorePreset()
        Settings.Set("NeoLPackCustom", "")
        Settings.Set("NeoLPackMode", "preset")
    End Sub

    ''' <summary>自定义相对当前预设改动了几组分类（下拉框显示用）。</summary>
    Public Function CustomChangedGroupCount(Manifest As PackManifest) As Integer
        If Manifest?.Files Is Nothing OrElse Not IsCustom() Then Return 0
        Dim Count As Integer = 0
        For Each Group In AllOptionalGroups
            Dim Changed As Boolean = Manifest.Files.Any(
                Function(F) F IsNot Nothing AndAlso
                            String.Equals(F.Group, Group, StringComparison.OrdinalIgnoreCase) AndAlso
                            IsSelected(F) <> If(EffectivePreset() = PresetFull, F.PresetFull, F.PresetLite))
            If Changed Then Count += 1
        Next
        Return Count
    End Function

    Private Function CustomIds() As HashSet(Of String)
        Dim Raw As String = Settings.Get(Of String)("NeoLPackCustom")
        Dim Ids As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        If Raw = "" OrElse Raw = "-" Then Return Ids
        For Each Id In Raw.Split(","c)
            If Id.Trim() <> "" Then Ids.Add(Id.Trim())
        Next
        Return Ids
    End Function

    ''' <summary>某模组在当前选择下是否安装。</summary>
    Public Function IsSelected(Entry As PackFileEntry) As Boolean
        If Entry Is Nothing Then Return False
        If Entry.Group = "core" OrElse String.IsNullOrWhiteSpace(Entry.Id) Then Return True
        If IsCustom() AndAlso Settings.Get(Of String)("NeoLPackCustom") <> "" Then Return CustomIds().Contains(Entry.Id)
        Return If(EffectivePreset() = PresetFull, Entry.PresetFull, Entry.PresetLite)
    End Function

    ''' <summary>同步时要安装的模组 id 集合。</summary>
    Public Function GetSelectedIds(Manifest As PackManifest) As HashSet(Of String)
        Dim Ids As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        If Manifest?.Files Is Nothing Then Return Ids
        For Each Entry In Manifest.Files
            If Entry IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(Entry.Id) AndAlso IsSelected(Entry) Then
                Ids.Add(Entry.Id)
            End If
        Next
        Return Ids
    End Function

    ''' <summary>将模组 id 集合序列化为快照字符串（排序后逗号拼接；清单 id 不含逗号）。</summary>
    Public Function SerializeIdSnapshot(Ids As IEnumerable(Of String)) As String
        If Ids Is Nothing Then Return ""
        Dim Clean = Ids.Where(Function(I) Not String.IsNullOrWhiteSpace(I)).
            Select(Function(I) I.Trim()).
            Distinct(StringComparer.OrdinalIgnoreCase).
            OrderBy(Function(I) I, StringComparer.OrdinalIgnoreCase).
            ToList()
        Return String.Join(",", Clean)
    End Function

    ''' <summary>将快照字符串解析为模组 id 集合（空串返回空集）。</summary>
    Public Function ParseIdSnapshot(Raw As String) As HashSet(Of String)
        Dim Ids As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        If String.IsNullOrWhiteSpace(Raw) Then Return Ids
        For Each Part In Raw.Split(","c)
            Dim Trimmed As String = Part.Trim()
            If Trimmed <> "" Then Ids.Add(Trimmed)
        Next
        Return Ids
    End Function

    ''' <summary>保存同步成功时实际使用的模组 id 集合快照。</summary>
    Public Sub SaveSyncedIdsSnapshot(Ids As IEnumerable(Of String))
        Settings.Set("NeoLPackSyncedIds", SerializeIdSnapshot(Ids))
    End Sub

    ''' <summary>清空已同步快照（更改游戏目录后旧快照不再适用）。</summary>
    Public Sub ClearSyncedIdsSnapshot()
        Settings.Set("NeoLPackSyncedIds", "")
    End Sub

    ''' <summary>勾选/取消一个可选模组，进入自定义并记住。</summary>
    Public Sub SetModSelected(Manifest As PackManifest, ModId As String, Selected As Boolean)
        Dim Ids As HashSet(Of String) = GetSelectedIds(Manifest)
        '只存可选模组，core 不进自定义集合
        Ids.RemoveWhere(Function(Id) Manifest.Files.Any(
            Function(F) F IsNot Nothing AndAlso String.Equals(F.Id, Id, StringComparison.OrdinalIgnoreCase) AndAlso F.Group = "core"))
        If Selected Then Ids.Add(ModId) Else Ids.Remove(ModId)
        Settings.Set("NeoLPackCustom", If(Ids.Count = 0, "-", String.Join(",", Ids.OrderBy(Function(I) I))))
    End Sub

    ''' <summary>整组开关（风景沉浸/建筑生电/装饰/额外增强）。</summary>
    Public Sub SetGroupSelected(Manifest As PackManifest, Group As String, Selected As Boolean)
        If Manifest?.Files Is Nothing Then Return
        For Each Entry In Manifest.Files.Where(
            Function(F) F IsNot Nothing AndAlso String.Equals(F.Group, Group, StringComparison.OrdinalIgnoreCase))
            SetModSelected(Manifest, Entry.Id, Selected)
        Next
    End Sub

    ''' <summary>某分类已选/总数（清单未加载时返回 0/0）。</summary>
    Public Function GroupCounts(Manifest As PackManifest, Group As String) As (Selected As Integer, Total As Integer)
        If Manifest?.Files Is Nothing Then Return (0, 0)
        Dim Entries = Manifest.Files.Where(
            Function(F) F IsNot Nothing AndAlso String.Equals(F.Group, Group, StringComparison.OrdinalIgnoreCase)).ToList()
        Return (Entries.Where(Function(F) IsSelected(F)).Count(), Entries.Count)
    End Function

    Public Function GroupName(Group As String) As String
        Select Case If(Group, "").ToLowerInvariant()
            Case "scenery" : Return "风景沉浸"
            Case "building" : Return "建筑生电"
            Case "decor" : Return "装饰"
            Case "extra" : Return "额外增强"
            Case "shader-low" : Return "低配光影"
            Case "shader-mid" : Return "中配光影"
            Case "shader-high" : Return "高配光影"
            Case "rp-anim" : Return "生物动画"
            Case "rp-tex" : Return "材质优化"
            Case "rp-ui" : Return "界面边框"
            Case Else : Return "核心"
        End Select
    End Function

    Public Function SizeText(Bytes As Long) As String
        If Bytes >= 1048576 Then Return $"{Bytes / 1048576.0:0.#} MB"
        If Bytes >= 1024 Then Return $"{Bytes / 1024.0:0.#} KB"
        Return $"{Bytes} B"
    End Function

    ''' <summary>下载源偏好：auto 自动测速 / official Modrinth 官方 / mcim MCIM 镜像 / neol 森域长物镜像（阿里云）。手动选记住，不被测速覆盖。</summary>
    Public Function DownloadSource() As PackDownloadSource
        Return PackDownloadSources.Parse(Settings.Get(Of String)("NeoLDownloadSource"))
    End Function

    Public Sub SetDownloadSource(Source As PackDownloadSource)
        Dim Value As String = PackDownloadSources.KindOf(Source)
        Settings.Set("NeoLDownloadSource", If(Value = "", "auto", Value))
    End Sub

    ''' <summary>当前选择的总下载体积。</summary>
    Public Function SelectedSize(Manifest As PackManifest) As Long
        If Manifest?.Files Is Nothing Then Return 0
        Return Manifest.Files.Where(Function(F) F IsNot Nothing AndAlso IsSelected(F)).Sum(Function(F) F.Size)
    End Function

End Module
