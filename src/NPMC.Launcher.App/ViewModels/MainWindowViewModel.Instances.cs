using System.Collections.ObjectModel;
using System.Windows.Input;
using NPMC.Launcher.App.Diagnostics;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Infrastructure.Storage;

namespace NPMC.Launcher.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private InstanceListItem? _selectedInstance;

    private bool IsSelectedInstanceIdle() =>
        !_changingStorage && SelectedInstance is not null && !IsSelectedInstanceRunning;

    private InstanceListItem? FindInstance(string id) =>
        Instances.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));

    // ---- 实例 ----

    public ObservableCollection<InstanceListItem> Instances { get; } = new();

    /// <summary>
    /// 列表实际绑定的集合（受「只显示收藏」过滤）。
    /// 实例的增删改仍然只动 <see cref="Instances"/>，改完调 <see cref="RefreshVisibleInstances"/> 同步过来 ——
    /// 这样排序、持久化、统计这些逻辑不用关心过滤状态。
    /// </summary>
    public ObservableCollection<InstanceListItem> VisibleInstances { get; } = new();

    private readonly HashSet<string> _favoriteIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _showFavoritesOnly;

    /// <summary>只显示收藏的实例。</summary>
    public bool ShowFavoritesOnly
    {
        get => _showFavoritesOnly;
        set
        {
            if (!SetProperty(ref _showFavoritesOnly, value)) return;
            RefreshVisibleInstances();
        }
    }

    /// <summary>有没有任何实例（与过滤无关）。</summary>
    public bool IsEmpty => Instances.Count == 0;

    /// <summary>有实例，但「只显示收藏」把它们全挡住了 —— 需要单独一句空状态提示。</summary>
    public bool IsFilteredEmpty => !IsEmpty && VisibleInstances.Count == 0;

    public string FavoritesFilterHint => _favoriteIds.Count == 0
        ? "还没有收藏的实例：点实例行右边的 ☆ 收藏"
        : "当前没有收藏的实例（收藏的实例可能已被删除）";

    /// <summary>
    /// 收藏 / 取消收藏，并立即落盘。
    ///
    /// 位置规则（与用户确认）：收藏 → 直接顶到**收藏组最前**；
    /// 取消收藏 → 移到**非收藏组的第一个**（也就是收藏组下方第一行）。
    /// 组内其余项顺序不变。
    /// </summary>
    public void ToggleFavorite(InstanceListItem item)
    {
        if (item.IsFavorite)
        {
            item.IsFavorite = false;
            _favoriteIds.Remove(item.Id);
            Status = $"已取消收藏「{item.Name}」";
        }
        else
        {
            item.IsFavorite = true;
            _favoriteIds.Add(item.Id);
            Status = $"已收藏「{item.Name}」";
        }

        PersistFavorites();

        // 先按"顶到组首"重排 Instances，再刷新可见列表（内部是最小 diff，不整表重建）
        ApplyDisplayOrder(PinToGroupTop(Instances.ToList(), item));
        RefreshVisibleInstances();

        // 顺序变了要落盘，否则下次启动会回到旧位置
        _ = PersistInstanceOrderAsync(Instances.Select(instance => instance.Id).ToList());
    }

    /// <summary>
    /// 把 <paramref name="item"/> 顶到它所在组的最前面，其余项保持原相对顺序。
    /// 组由 <see cref="InstanceListItem.IsFavorite"/> 决定（调用前必须已经改好）。
    /// </summary>
    public static List<InstanceListItem> PinToGroupTop(
        IReadOnlyList<InstanceListItem> items,
        InstanceListItem item)
    {
        var favorites = new List<InstanceListItem>();
        var others = new List<InstanceListItem>();

        foreach (var current in items)
        {
            if (ReferenceEquals(current, item)) continue;
            (current.IsFavorite ? favorites : others).Add(current);
        }

        var ordered = new List<InstanceListItem>(items.Count);
        if (item.IsFavorite)
        {
            ordered.Add(item);
            ordered.AddRange(favorites);
            ordered.AddRange(others);
        }
        else
        {
            ordered.AddRange(favorites);
            ordered.Add(item);
            ordered.AddRange(others);
        }

        return ordered;
    }

    private void PersistFavorites() => InstanceFavoritesStore.Save(_launcher, _favoriteIds);

    private string _instanceSearchText = string.Empty;

    /// <summary>
    /// 实例列表的搜索词：匹配实例名、目录 id、游戏版本号、整合包名。
    /// 实例多的时候（几十个）滚列表很麻烦，直接按版本名筛出来最快。
    ///
    /// 注意 setter 必须容忍 null：TextBox 在首次绑定和清空时会推 null 进来，
    /// 之前直接存进字段再 .Trim() 就抛了 NullReferenceException，
    /// Avalonia 会把它画成输入框上的红框提示（2026-11-08 实际踩到）。
    /// </summary>
    public string InstanceSearchText
    {
        get => _instanceSearchText;
        set
        {
            var normalized = value ?? string.Empty;
            if (!SetProperty(ref _instanceSearchText, normalized)) return;
            RefreshVisibleInstances();
        }
    }

    /// <summary>去掉首尾空白的搜索词（永远不为 null）。</summary>
    private string InstanceSearchQuery => (_instanceSearchText ?? string.Empty).Trim();

    /// <summary>
    /// 搜索匹配：实例名 / 目录 id / 游戏版本号 / 整合包名。
    ///
    /// ModpackName 是 <c>string?</c>（非整合包实例为 null），这里必须容忍 null ——
    /// 之前直接 .Contains 让一敲搜索就抛 NullReferenceException。
    /// </summary>
    public static bool MatchesInstance(InstanceListItem item, string query)
    {
        return item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
               || item.VersionId.Contains(query, StringComparison.OrdinalIgnoreCase)
               || (item.ModpackName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    /// <summary>
    /// 按过滤条件同步可见列表；尽量保持当前选中项。
    ///
    /// 关键：**不能 Clear() 再整批重加**。那样等于把 ItemsSource 重置，
    /// ListBox 的选中/hover 索引会被保留到"新列表的同一位置"，
    /// 于是收藏最后一项时，高亮会先跳到当前实例、再闪到索引对称的那一行
    /// （2026-11-08 实测就是这个现象）。这里改成最小 diff：
    /// 只删该消失的、按顺序插入/移动该出现的，其余条目的容器保持不动。
    /// </summary>
    private void RefreshVisibleInstances()
    {
        var selectedId = _selectedInstance?.Id;
        var query = InstanceSearchQuery;

        var desired = new List<InstanceListItem>(Instances.Count);
        // 收藏组永远排在最前：这样「只显示收藏」时整个可见列表就是这一组，
        // 拖动只在组内挪，不需要考虑和非收藏项的相对位置。
        foreach (var instance in BuildDisplayOrder(Instances))
        {
            if (_showFavoritesOnly && !_favoriteIds.Contains(instance.Id)) continue;
            if (query.Length > 0 && !MatchesInstance(instance, query)) continue;
            desired.Add(instance);
        }

        // 内容没变就一个元素都不动（收藏/取消收藏时最常见的路径）
        if (desired.Count != VisibleInstances.Count || !desired.SequenceEqual(VisibleInstances))
        {
            // 1) 删掉不再需要的
            for (var i = VisibleInstances.Count - 1; i >= 0; i--)
            {
                if (!desired.Contains(VisibleInstances[i]))
                {
                    VisibleInstances.RemoveAt(i);
                }
            }

            // 2) 按目标顺序插入 / 移动到正确位置
            for (var i = 0; i < desired.Count; i++)
            {
                var item = desired[i];
                var existing = VisibleInstances.IndexOf(item);
                if (existing < 0)
                {
                    VisibleInstances.Insert(i, item);
                }
                else if (existing != i)
                {
                    VisibleInstances.Move(existing, i);
                }
            }
        }

        // 过滤后选中项可能被挡住：优先保持原来那个，否则退回第一行。
        // 必须走属性 setter —— 概览页的内存/窗口字段、启动按钮的可用性、
        // 内容页签与能力判断全靠 setter 里那串刷新。直接改字段会导致
        // 选中项变了但字段空白、启动按钮是灰的（2026-11-08 实测踩到）。
        var keep = selectedId is null
            ? null
            : VisibleInstances.FirstOrDefault(item =>
                string.Equals(item.Id, selectedId, StringComparison.OrdinalIgnoreCase));

        var next = keep ?? VisibleInstances.FirstOrDefault();
        if (!ReferenceEquals(next, _selectedInstance))
        {
            SelectedInstance = next;
        }

        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(ShowInstanceHeader));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsFilteredEmpty));
        OnPropertyChanged(nameof(FavoritesFilterHint));
        OnPropertyChanged(nameof(FilterEmptyTitle));
        OnPropertyChanged(nameof(FilterEmptyHint));
        RaisePaneVisibilityChanged();
    }

    /// <summary>过滤后空状态的标题：搜索与收藏是两种不同的空，别混成一句话。</summary>
    public string FilterEmptyTitle => InstanceSearchQuery.Length > 0
        ? "没有匹配的实例"
        : "没有收藏的实例";

    public string FilterEmptyHint => InstanceSearchQuery.Length > 0
        ? $"没有实例名 / 版本号 / 整合包名包含「{InstanceSearchQuery}」的实例；点 Esc 或清空搜索框可看全部"
        : FavoritesFilterHint;

    public InstanceListItem? SelectedInstance
    {
        get => _selectedInstance;
        set
        {
            var previous = _selectedInstance;
            if (!SetProperty(ref _selectedInstance, value)) return;

            if (previous is not null && _launches.TryGetValue(previous.Id, out var previousLaunch))
                previousLaunch.CancelConfirmation();
            OnPropertyChanged(nameof(CurrentLaunch));
            ClearLaunchDiagnosis();

            MemoryTrace.Write("switch:before-release", $"from={previous?.Id ?? "-"} to={value?.Id ?? "-"}");

            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(ShowInstanceHeader));
            RaisePaneVisibilityChanged();

            // 概览页的可编辑字段都从 SelectedInstance 取值，切换实例时必须重算
            OnPropertyChanged(nameof(MemoryMb));
            // 内存框绑的是 EffectiveMemoryMb（自动模式下显示自动算出的值）：
            // 漏发这条通知会让输入框停在"未选中实例"时的空值（2026-11-09 实测）
            OnPropertyChanged(nameof(EffectiveMemoryMb));
            _migrationConfirmation = null;
            OnPropertyChanged(nameof(IsSelectedInstanceUnisolated));
            OnPropertyChanged(nameof(MigrateIsolationText));
            OnPropertyChanged(nameof(AutoMemory));
            OnPropertyChanged(nameof(MemoryAutoHint));
            OnPropertyChanged(nameof(WindowWidth));
            OnPropertyChanged(nameof(WindowHeight));
            SyncPresetFromInstance();
            NotifyAdvancedOptionsChanged();
            OnPropertyChanged(nameof(IsSelectedInstanceRunning));
            OnPropertyChanged(nameof(LaunchButtonText));

            // 导出表单也属于"跟着实例走"：包名与内容摘要必须换成新实例的。
            // 否则会拿上一个实例的名字去导出（用户实测： 95 个 Mod 的摘要留在 6 个 Mod 的实例上）
            RefreshExportForm(force: true);

            RaiseFolderVisibilityChanged();
            RaiseCommandStates();
            UpdateLogTimer();

            // 搜索结果绑定在 实例的游戏版本 加载器上，换实例后它们已不成立
            ResetSearchState();

            // 存档列表跟着实例走：换实例时先丢掉"正在管理的世界"，再按新实例重新枚举。
            // 否则会保留上一个实例的世界（点进去还会打开别人的存档目录）。
            if (IsDataPackTab)
            {
                DataPackWorld = null;
                LoadWorlds();
                RaiseWorldViewChanged();
            }

            // 页签上的数量（模组/资源包/光影/存档）必须跟实例走。
            // 以前只有 RefreshContentAsync 会刷新数量，停在「日志」页换实例时
            // 数字就留在上一个实例上（明明 2 个资源包，页签写 3）个
            var counts = RefreshCountsAsync(value);
            var content = IsLogTab ? RefreshLogAsync() : RefreshContentAsync();

            _deleteConfirmPending = false;
            DeleteInstanceText = "删除实例";
            IsRenaming = false;

            // 换实例 → 重新判断该实例能不能用模组/光影
            var capabilities = Task.CompletedTask;
            if (value is { } selectedInstance)
            {
                capabilities = RefreshCapabilitiesAsync(selectedInstance);
                SyncAccountChoice(selectedInstance.Model);
                LoadBlockedModsForSelectedInstance(value);
                ReleaseContentIcons();
                MemoryTrace.Write("switch:after-release", $"instance={value.Id}");
            }

            // 先同步清空 Java 那一行再异步填充：否则会短暂显示上一个实例的 Java（慢一拍）
            _javaChoicesReady = false;
            JavaChoices.Clear();
            _selectedJavaChoice = null;
            OnPropertyChanged(nameof(SelectedJavaChoice));
            JavaRequirementText = "";
            JavaHint = "正在读取该实例需要的 Java…";

            // 换实例 → 重新列出可用的 Java（概览页那一行要用）
            SelectionRefresh = Task.WhenAll(counts, content, capabilities, LoadJavaChoicesAsync(value));
        }
    }

    // 选中实例后仍有后台读取版本文件的任务。需要释放实例目录时可等待本轮刷新。
    internal Task SelectionRefresh { get; private set; } = Task.CompletedTask;

    public bool HasSelection => SelectedInstance is not null;

    // ---- 实例加载 ----

    public async Task LoadAsync()
    {
        // NPMC_TIMING=1 时把各阶段耗时写进 logs/launcher.log（默认关闭）
        var timing = new LoadTiming(_launcher.Root);

        // 安装器中断/崩溃时不会自己收尾，临时目录会一直堆着（实测 90 MB+）：
        // 启动时清掉 3 天前的残留，清理不记录耗时（很快）。
        try
        {
            var stale = CacheInventory.CleanStaleEntries(_launcher.TempRoot, TimeSpan.FromDays(3));
            if (stale > 0) LauncherLog.Write(_launcher.Root, $"清理陈旧临时目录：{stale} 项");
        }
        catch
        {
            // 清理失败不影响启动
        }

        IsBusy = true;
        try
        {
            var store = new JsonInstanceStore(_launcher);
            var catalog = new InstanceCatalog(await store.LoadAsync());
            timing.Mark("读取实例清单", $"count={catalog.Instances.Count}");

            // 用户在资源管理器里改了实例文件夹时，按目录里的标记把 Id / 显示名同步回去
            var reconcile = InstanceReconciler.Reconcile(_launcher, catalog);
            timing.Mark("对账实例目录", $"renamed={reconcile.Renamed.Count} missing={reconcile.MissingDirectories.Count}");

            if (reconcile.Renamed.Count > 0)
                await store.SaveAsync(catalog.Instances);

            Instances.Clear();
            foreach (var instance in catalog.Instances)
                Instances.Add(new InstanceListItem(_launcher, instance));

            // 每个条目构造时都会数一遍 mods/资源包/存档
            timing.Mark("构建实例条目", $"count={Instances.Count}（含内容计数扫描）");

            // 收藏是界面偏好：按 id 打回每个条目，再按过滤条件重建可见列表
            _favoriteIds.Clear();
            foreach (var id in InstanceFavoritesStore.Load(_launcher))
                _favoriteIds.Add(id);

            foreach (var item in Instances)
                item.IsFavorite = _favoriteIds.Contains(item.Id);
            timing.Mark("读取收藏");

            SyncRunningState();
            OnPropertyChanged(nameof(IsEmpty));

            RefreshVisibleInstances();
            timing.Mark("重建可见列表", $"visible={VisibleInstances.Count}");

            // 默认选中第一行；列表被过滤空时 RefreshVisibleInstances 已经把它置 null 了
            if (_selectedInstance is null)
                SelectedInstance = VisibleInstances.FirstOrDefault();
            timing.Mark("选定默认实例");

            // 账号页与实例概览的账号下拉都依赖账号列表，进实例页前先加载好
            await EnsureAccountsLoadedAsync();
            timing.Mark("加载账号");

            var problems = catalog.Validate();

            var status = Instances.Count == 0
                ? "还没有实例：去「下载」页选版本并「下载并创建实例」，或把整合包拖到下载页。"
                : problems.Count > 0
                    ? $"共 {Instances.Count} 个实例，其中 {problems.Count} 项数据有问题"
                    : $"共 {Instances.Count} 个实例";

            if (reconcile.Renamed.Count > 0)
                status += $"；已同步被改名的文件夹：{string.Join("、", reconcile.Renamed)}";

            if (reconcile.MissingDirectories.Count > 0)
                status += $"；{reconcile.MissingDirectories.Count} 个实例目录不存在（{string.Join("、", reconcile.MissingDirectories.Take(3))}…）";

            if (reconcile.UnmanagedDirectories.Count > 0)
                status += $"；{reconcile.UnmanagedDirectories.Count} 个未纳管目录（如 {string.Join("、", reconcile.UnmanagedDirectories.Take(3))}）";

            Status = status;

            timing.Mark("校验实例数据");

            await RefreshContentAsync();
            timing.Mark("扫描选中实例的内容", $"kind={SelectedTab?.ContentKind}");
            timing.Done();
            MemoryTrace.Write("load-done");
        }
        catch (Exception ex)
        {
            Instances.Clear();
            OnPropertyChanged(nameof(IsEmpty));
            SelectedInstance = null;
            Status = $"读取实例失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- 改名与排序----

    private bool _isRenaming;
    private string _renameText = "";

    /// <summary>概览页标题是否处于 改名"编辑态"</summary>
    public bool IsRenaming
    {
        get => _isRenaming;
        private set => SetProperty(ref _isRenaming, value);
    }

    public string RenameText
    {
        get => _renameText;
        set => SetProperty(ref _renameText, value);
    }

    public ICommand BeginRenameCommand { get; }
    public ICommand ConfirmRenameCommand { get; }
    public ICommand CancelRenameCommand { get; }

    private void BeginRename()
    {
        if (SelectedInstance is not { } instance) return;

        RenameText = instance.Name;
        IsRenaming = true;
    }

    private void CancelRename()
    {
        IsRenaming = false;
        Status = "已取消重命名";
    }

    /// <summary>
    /// 改名：显示名与实例目录一起改（Id 就是目录名）。
    /// 目录能安全改的前提是游戏没在跑；先移动目录再落盘，落盘失败会把目录挪回去。
    /// 不重建列表 —— 就地更新这一行，选中项与拖拽顺序都不受影响。
    /// </summary>
    private async Task ConfirmRenameAsync()
    {
        if (SelectedInstance is not { } instance) return;

        var name = RenameText.Trim();

        if (name.Length == 0)
        {
            Status = "实例名不能为空";
            return;
        }

        if (Instances.Any(item =>
                item.Id != instance.Id
                && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            Status = $"已有同名实例「{name}」，换一个名字";
            return;
        }

        if (IsSelectedInstanceRunning)
        {
            Status = "这个实例正在运行，先关闭游戏再改名（实例目录要跟着一起改）";
            return;
        }

        var oldId = instance.Id;
        var newId = InstanceId.MakeUnique(
            name, Instances.Where(item => item.Id != oldId).Select(item => item.Id));

        // 名字和目录都没变化：直接结束（但名字没变、目录没对上时仍要往下走 —— 用来同步旧数据）
        if (string.Equals(name, instance.Name, StringComparison.Ordinal)
            && string.Equals(newId, oldId, StringComparison.Ordinal))
        {
            IsRenaming = false;
            return;
        }

        var oldDirectory = Path.Combine(_launcher.Instances, oldId);
        var newDirectory = Path.Combine(_launcher.Instances, newId);
        var directoryMoved = false;

        try
        {
            if (!string.Equals(newId, oldId, StringComparison.Ordinal))
            {
                if (Directory.Exists(newDirectory))
                {
                    Status = $"目录已存在，改名失败：{newDirectory}";
                    return;
                }

                if (Directory.Exists(oldDirectory))
                {
                    Directory.Move(oldDirectory, newDirectory);
                    directoryMoved = true;
                }
            }

            var store = new JsonInstanceStore(_launcher);
            var catalog = new InstanceCatalog(await store.LoadAsync());

            var updated = catalog.Relocate(oldId, name, newId);
            if (updated is null)
            {
                if (directoryMoved) TryMoveDirectory(newDirectory, oldDirectory);
                Status = "实例已不存在，改名失败";
                return;
            }

            await store.SaveAsync(catalog.Instances);

            instance.ApplyModel(updated);
            IsRenaming = false;
            Status = oldId == updated.Id
                ? $"已重命名为「{updated.Name}」"
                : $"已重命名为「{updated.Name}」，目录 instances\\{updated.Id}";

            // 实例目录变了：目录入口、内容扫描、Java 候选都要按新路径重算
            RaiseFolderVisibilityChanged();
            OnPropertyChanged(nameof(SelectedInstance));
            _ = RefreshContentAsync();

            _javaChoicesReady = false;
            _ = LoadJavaChoicesAsync(instance);
        }
        catch (Exception ex)
        {
            if (directoryMoved) TryMoveDirectory(newDirectory, oldDirectory);

            Status = $"改名失败：{ex.GetBaseException().Message}";
        }
    }

    private static void TryMoveDirectory(string from, string to)
    {
        try
        {
            if (Directory.Exists(from) && !Directory.Exists(to)) Directory.Move(from, to);
        }
        catch
        {
            // 回滚失败时保留现状，状态栏已经给出错误
        }
    }

    /// <summary>
    /// 收藏的实例固定成组排在列表最前（组内仍按用户拖出来的顺序）。
    /// OrderByDescending 在 LINQ 里是稳定排序，所以收藏组与非收藏组内部都保持原有顺序。
    /// </summary>
    public static List<InstanceListItem> BuildDisplayOrder(IEnumerable<InstanceListItem> items)
        => items.OrderByDescending(item => item.IsFavorite).ToList();

    /// <summary>把 Instances 就地调整成给定顺序（逐个 Move，容器重建量最小）。</summary>
    private void ApplyDisplayOrder(List<InstanceListItem> desired)
    {
        for (var i = 0; i < desired.Count; i++)
        {
            var current = Instances.IndexOf(desired[i]);
            if (current >= 0 && current != i)
            {
                Instances.Move(current, i);
            }
        }
    }

    /// <summary>
    /// 这个实例能否拖到目标位置。
    ///
    /// 收藏组固定在最前，所以只有**同一组内**的拖动才有意义：
    /// 让收藏项插到非收藏项中间会破坏"收藏置顶"，让非收藏项插进收藏组同理。
    /// </summary>
    public static bool CanReorder(InstanceListItem moved, InstanceListItem target)
        => moved.IsFavorite == target.IsFavorite;

    /// <summary>
    /// 拖动排序：把 <paramref name="movedId"/> 挪到 <paramref name="targetId"/> 的位置。
    /// 用 ObservableCollection.Move 而不用 Clear+Add —— 后者会让 ListBox 丢掉选中项。
    /// </summary>
    public void MoveInstance(string movedId, string targetId)
    {
        if (string.Equals(movedId, targetId, StringComparison.OrdinalIgnoreCase)) return;

        var moved = FindInstance(movedId);
        var target = FindInstance(targetId);

        if (moved is null || target is null) return;

        if (!CanReorder(moved, target))
        {
            Status = moved.IsFavorite
                ? "收藏的实例固定在最前，不能拖到非收藏实例之间"
                : "非收藏实例不能插到收藏组里";
            return;
        }

        var selectedId = _selectedInstance?.Id;

        // 以"显示顺序"（收藏组在前）为基准移动，再把结果写回 Instances。
        var display = BuildDisplayOrder(Instances);
        var from = display.IndexOf(moved);
        var to = display.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;

        display.RemoveAt(from);
        display.Insert(to, moved);

        ApplyDisplayOrder(display);

        // Move 会让 ListBox 重建容器，期间 SelectedItem 可能被置空 —— 那会连带把右侧详情清掉。
        // 这里把原来的选中项装回去：拖动排序不该改变"正在看哪个实例"。
        if (selectedId is not null)
        {
            var keep = FindInstance(selectedId);
            if (keep is not null && !ReferenceEquals(keep, _selectedInstance))
            {
                SelectedInstance = keep;
            }
        }

        RefreshVisibleInstances();

        // 兜底：ListBox 重建容器后可能在下一帧才把 SelectedItem 置空。
        // 只要拖动前那个实例还在，就选回去 —— 拖动排序不该把右侧详情清掉。
        if (selectedId is not null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_selectedInstance is not null) return;

                var restore = FindInstance(selectedId);
                if (restore is not null)
                {
                    SelectedInstance = restore;
                }
            });
        }

        Status = $"已移动「{moved.Name}」";
        _ = PersistInstanceOrderAsync(Instances.Select(item => item.Id).ToList());
    }

    // ---- 不隔离实例的迁移 ----

    private object? _migrationConfirmation;
    private bool _changingStorage;

    /// <summary>当前选中的实例是不是"不隔离"（mods / 存档与其它实例共用）。</summary>
    public bool IsSelectedInstanceUnisolated =>
        SelectedInstance?.Model.Isolation == IsolationLevel.None;

    /// <summary>迁移按钮文案：第一次点是"改为版本隔离"，再点一次才真的复制文件。</summary>
    public string MigrateIsolationText => _migrationConfirmation is not null
        ? "再点一次确认迁移"
        : "改为版本隔离";

    public ICommand MigrateIsolationCommand { get; }

    /// <summary>
    /// 把"不隔离"实例迁到"版本隔离"。
    ///
    /// 不隔离的实例，mods/config/saves 实际就在共享根目录里；切换前必须先把这些内容
    /// 复制进实例自己的目录，否则启动器会去空目录找文件（"模组全没了"）。
    /// 复制而不是移动：共享根里的文件可能还被其它不隔离实例使用。
    /// </summary>
    private async Task MigrateIsolationAsync()
    {
        if (SelectedInstance is not { } instance) return;
        if (instance.Model.Isolation != IsolationLevel.None) return;

        _deleteConfirmPending = false;
        DeleteInstanceText = "删除实例";
        var confirmed = _migrationConfirmation is not null;
        _migrationConfirmation = null;
        OnPropertyChanged(nameof(MigrateIsolationText));
        if (Instances.Any(i => i.Model.Isolation == IsolationLevel.None && _running.Contains(i.Id)))
        {
            Status = "请先关闭正在使用共享目录的游戏，再迁移。";
            return;
        }

        var storage = new InstanceStorage(_launcher);
        try
        {
            if (!confirmed)
            {
                var (files, bytes) = await Task.Run(storage.Preview);
                if (SelectedInstance != instance || _changingStorage || _deleteConfirmPending) return;
                var confirmation = _migrationConfirmation = new object();
                OnPropertyChanged(nameof(MigrateIsolationText));
                Status = $"将为「{instance.Name}」迁移 {files} 个文件（{FormatBytes(bytes)}），共享原件保留。"
                       + "同名同内容复用，内容不同则停止。再点一次确认改为版本隔离。";
                _ = ExpireMigrationAsync(confirmation);
                return;
            }

            _changingStorage = true;
            RaiseCommandStates();
            Status = $"正在迁移「{instance.Name}」…";
            var (copied, reused) = await Task.Run(() => storage.MigrateAsync(instance.Model));
            await LoadAsync();
            SelectedInstance = FindInstance(instance.Id);
            Status = $"「{instance.Name}」已改为版本隔离，复制 {copied} 个文件，复用 {reused} 个文件。";
            LauncherLog.Write(_launcher.Root, Status);
        }
        catch (Exception ex)
        {
            Status = $"迁移失败：{ex.GetBaseException().Message}";
        }
        finally
        {
            if (confirmed)
            {
                _changingStorage = false;
                RaiseCommandStates();
            }
        }
    }

    private async Task ExpireMigrationAsync(object confirmation)
    {
        await Task.Delay(TimeSpan.FromSeconds(10));
        if (_migrationConfirmation != confirmation) return;
        _migrationConfirmation = null;
        OnPropertyChanged(nameof(MigrateIsolationText));
    }

    private async Task PersistInstanceOrderAsync(IReadOnlyList<string> orderedIds)
    {
        try
        {
            var store = new JsonInstanceStore(_launcher);
            var catalog = new InstanceCatalog(await store.LoadAsync());

            catalog.Reorder(orderedIds);
            await store.SaveAsync(catalog.Instances);
        }
        catch (Exception ex)
        {
            Status = $"保存实例顺序失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"保存实例顺序失败 → {ex.GetBaseException().Message}");
        }
    }

    public ICommand DeleteInstanceCommand { get; }
    public ICommand CopyInstanceCommand { get; }

    // ---- 删除实例 ----

    private bool _deleteConfirmPending;
    private string _deleteInstanceText = "删除实例";

    /// <summary>删除按钮文案：第一次点变成"再次点击确认"。</summary>
    public string DeleteInstanceText
    {
        get => _deleteInstanceText;
        private set => SetProperty(ref _deleteInstanceText, value);
    }

    /// <summary>
    /// 删除实例。分两步点击确认，避免误删 —— 这里会连同实例目录一起删掉，不可恢复。
    /// 只删实例目录，共享的 versions/libraries/assets 一律不动。
    /// </summary>
    private async Task DeleteInstanceAsync()
    {
        if (SelectedInstance is not { } instance) return;

        if (IsSelectedInstanceRunning)
        {
            Status = "这个实例正在运行，先关闭游戏再删除实例。";
            return;
        }

        _migrationConfirmation = null;
        OnPropertyChanged(nameof(MigrateIsolationText));
        if (!_deleteConfirmPending)
        {
            _deleteConfirmPending = true;
            DeleteInstanceText = "再次点击确认删除";
            Status = new InstanceLayout(_launcher, instance.Model).OwnsGameDirectory
                ? $"将删除实例「{instance.Name}」及其目录 {instance.GameDirectory}（不可恢复）。再点一次确认。"
                : $"仅移除实例「{instance.Name}」，保留共享游戏目录及全部文件。再点一次确认。";

            // 8 秒内没再点就自动取消，避免按钮一直处于 确认"状态
            _ = Task.Delay(TimeSpan.FromSeconds(8)).ContinueWith(_ =>
            {
                if (!_deleteConfirmPending) return;
                _deleteConfirmPending = false;
                DeleteInstanceText = "删除实例";
            }, TaskScheduler.FromCurrentSynchronizationContext());

            return;
        }

        _deleteConfirmPending = false;
        DeleteInstanceText = "删除实例";

        _changingStorage = true;
        RaiseCommandStates();
        try
        {
            await new InstanceStorage(_launcher).RemoveAsync(instance.Model);
            Status = $"已删除实例「{instance.Name}」";
            LauncherLog.Write(_launcher.Root, Status);
        }
        catch (Exception ex)
        {
            Status = $"删除失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, Status);
        }
        finally
        {
            var result = Status;
            await LoadAsync();
            Status = result;
            _changingStorage = false;
            RaiseCommandStates();
        }
    }

    private async Task CopyInstanceAsync()
    {
        if (SelectedInstance is not { } source || IsSelectedInstanceRunning) return;

        if (source.Model.Isolation == IsolationLevel.None)
        {
            Status = "无隔离实例与启动器共用游戏目录，不能直接复制；请先改成版本隔离。";
            return;
        }

        Status = $"正在复制实例「{source.Name}」…";

        try
        {
            var store = new JsonInstanceStore(_launcher);
            var catalog = new InstanceCatalog(await store.LoadAsync());
            var name = UniqueName(catalog, source.Name + " 副本");
            var settings = source.Model.Settings with
            {
                ExtraJvmArguments = source.Model.Settings.ExtraJvmArguments.ToList(),
            };

            var clone = catalog.Add(name, source.VersionId, source.Model.Isolation, settings);
            await store.SaveAsync(catalog.Instances);

            var layout = new InstanceLayout(_launcher, clone);
            layout.EnsureDirectories();

            await Task.Run(() => InstanceStorage.CopyInstanceDirectory(source.GameDirectory, layout.GameDirectory));

            await LoadAsync();
            SelectedInstance = Instances.FirstOrDefault(item => item.Id == clone.Id);
            Status = $"已复制实例「{source.Name}」→「{clone.Name}」";
            LauncherLog.Write(_launcher.Root,
                $"复制实例 {source.Name} → {clone.Name}：{source.GameDirectory} → {layout.GameDirectory}");
        }
        catch (Exception ex)
        {
            Status = $"复制实例失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"复制实例失败 → {ex.GetBaseException().Message}");
        }
    }

    /// <summary>重名时加序号，避免两个实例同名到分不清。</summary>
    private static string UniqueName(InstanceCatalog catalog, string name)
    {
        var baseName = string.IsNullOrWhiteSpace(name) ? "整合包" : name.Trim();
        var candidate = baseName;

        for (var index = 2;
             catalog.Instances.Any(item => string.Equals(item.Name, candidate, StringComparison.OrdinalIgnoreCase));
             index++)
        {
            candidate = $"{baseName} ({index})";
        }

        return candidate;
    }
}
