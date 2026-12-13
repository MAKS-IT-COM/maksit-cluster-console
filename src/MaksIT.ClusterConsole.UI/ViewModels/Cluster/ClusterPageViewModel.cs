using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MaksIT.Results;
using MaksIT.ClusterConsole.Shared;
using MaksIT.ClusterConsole.Shared.Chat;
using MaksIT.ClusterConsole.Client.Ollama;
using MaksIT.ClusterConsole.Client.Cluster;
using MaksIT.ClusterConsole.Client.KubeConfig;
using MaksIT.ClusterConsole.UI.ViewModels.Shell;
using MaksIT.ClusterConsole.UI.ViewModels.Storage;


namespace MaksIT.ClusterConsole.UI.ViewModels.Cluster;

public partial class ClusterPageViewModel : ObservableObject, IDisposable {
  private readonly ClusterWorkspace _workspace;
  private readonly ConfigurationFileService _configuration;
  private readonly ClusterChatService _chat;
  private readonly Action<string> _setStatus;
  private CancellationTokenSource? _watchCts;
  private DispatcherTimer? _refreshTimer;
  private bool _refreshBusy;
  private bool _timerBusy;
  private bool _watchHealthy;
  private int _watchGeneration;
  private DateTimeOffset _lastHeavyRefresh = DateTimeOffset.MinValue;
  private DateTimeOffset _lastUsageSample = DateTimeOffset.MinValue;
  private static readonly TimeSpan HeavyRefreshInterval = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan UsageSampleInterval = TimeSpan.FromSeconds(15);
  private bool _hasDaprCrd;
  private bool _hasLonghornCrd;
  private bool _hasCnpgCrd;
  private bool _syncingNamespace;
  private bool _syncingLayout;
  private readonly List<ResourceRow> _listedRows = [];
  private readonly Dictionary<string, RecurringRun> _recurringRuns = new(StringComparer.Ordinal);
  private readonly Dictionary<string, ColumnFilterViewModel> _columnFilters = new(StringComparer.Ordinal);
  private JsonObject? _editDocument;
  private string? _detailsUid;
  private bool _loadingDetails;
  private bool _updatingPodContext;
  private string? _rebindUid;
  private readonly List<string> _selectedUids = [];
  private IReadOnlyList<ResourceRow> _selectedRows = [];
  private bool _syncingSelection;
  private Task _detailsLoad = Task.CompletedTask;
  private S3BrowserViewModel? _s3Browser;
  private bool _s3Ready;

  public ClusterPageViewModel(
    KubeContextInfo context,
    ClusterWorkspace workspace,
    ConfigurationFileService configuration,
    IOllamaChatClient ollama,
    Action<string> setStatus) {
    Context = context;
    _workspace = workspace;
    _configuration = configuration;
    _chat = new ClusterChatService(ollama, workspace);
    _setStatus = setStatus;
    selectedNamespace = NormalizeNamespace(_configuration.Current.NamespaceFor(context.Name));
    Overview = new ClusterOverviewViewModel(
      _workspace,
      _configuration,
      _setStatus,
      () => IsClusterDashboard,
      text => OverviewText = text);
    Workloads = new WorkloadsBoardViewModel(
      _workspace,
      () => SelectedNamespace,
      () => Name,
      text => OverviewText = text,
      _setStatus,
      OpenWorkloadKind);
    Helm = new HelmDetailsViewModel(
      _workspace,
      DetailsStillCurrent,
      text => OverviewText = text,
      text => EventsText = text,
      SetYaml);
    Chat = new ClusterChatViewModel(_configuration, _chat, ChatSelection);
    shoulderCollapsed = _configuration.Current.Layout.ShoulderCollapsed;
    Terminal = new PodTerminalViewModel(_workspace, CurrentShellTarget, () => SelectedTab == DetailTab.Terminal);
    Logs = new PodLogsViewModel(_workspace, CurrentLogTarget);
  }

  public ClusterOverviewViewModel Overview { get; }

  public WorkloadsBoardViewModel Workloads { get; }

  public HelmDetailsViewModel Helm { get; }

  public ClusterChatViewModel Chat { get; }

  public PodTerminalViewModel Terminal { get; }

  public PodLogsViewModel Logs { get; }

  public KubeContextInfo Context { get; }

  public string Name => Context.Name;

  public ClusterWorkspace Workspace => _workspace;

  public ObservableCollection<NavGroupViewModel> Navigator { get; } = [];

  public ObservableCollection<ResourceRow> Rows { get; } = [];

  public ObservableCollection<PortForwardItemViewModel> PortForwards { get; } = [];

  public ObservableCollection<ResourceRow> RelatedPods { get; } = [];

  public ObservableCollection<NodeCachedImage> NodeImages { get; } = [];

  public ObservableCollection<PodContainer> Containers { get; } = [];

  public ObservableCollection<DataEntryViewModel> DataEntries { get; } = [];

  [ObservableProperty]
  private DataEntryViewModel? selectedDataEntry;

  public bool HasSelectedDataEntry => SelectedDataEntry is not null;

  [ObservableProperty]
  private NavigatorItem? selectedNavItem;

  [ObservableProperty]
  private ResourceRow? selectedRow;

  public IReadOnlyList<ResourceRow> SelectedRows =>
    _selectedRows;

  public event Action<IReadOnlyList<ResourceRow>>? SelectedRowsRestored;

  public bool SyncingSelection =>
    _syncingSelection;

  [ObservableProperty]
  private ResourceRow? selectedRelatedPod;

  [ObservableProperty]
  private PodContainer? selectedContainer;

  [ObservableProperty]
  private string selectedNamespace = Configuration.AllNamespaces;

  [ObservableProperty]
  private string filter = string.Empty;

  [ObservableProperty]
  private string overviewText = string.Empty;

  [ObservableProperty]
  private string yamlText = string.Empty;

  [ObservableProperty]
  private string eventsText = string.Empty;

  [ObservableProperty]
  private string nodeImagesCaption = string.Empty;

  [ObservableProperty]
  private string logsText = string.Empty;

  [ObservableProperty]
  private string terminalText = string.Empty;

  [ObservableProperty]
  private string selectedTab = DetailTab.Overview;

  [ObservableProperty]
  private int scaleReplicas = 1;

  [ObservableProperty]
  private string labelSelector = string.Empty;

  [ObservableProperty]
  private string resizeStorage = "1Gi";

  [ObservableProperty]
  private string debugImage = "busybox:1.36";

  [ObservableProperty]
  private int forwardLocalPort = 8080;

  [ObservableProperty]
  private int forwardContainerPort = 80;

  [ObservableProperty]
  private int rebindLocalPort = 8080;

  [ObservableProperty]
  private bool isDirty;

  public bool CanScale =>
    HasSelectedRow && SelectedResourceRef()?.Actions.CanScale == true;

  public bool CanRestart =>
    HasSelectedRow && SelectedResourceRef()?.Actions.CanRestart == true;

  public bool CanDelete =>
    HasSelectedRow && SelectedResourceRef()?.Actions.CanDelete == true;

  public bool CanForceDelete =>
    CanDelete && SelectedDescriptor?.Kind != "Namespace";

  public bool CanDeleteNamespace =>
    SelectedDescriptor?.Kind == "Namespace" && DeletableNamespaceNames.Count > 0;

  public bool CanBrowseFiles =>
    HasSelectedRow
    && SelectedDescriptor?.Id is "persistentvolumes" or "persistentvolumeclaims";

  public event Action<VolumeFilesViewModel>? VolumeFilesRequested;

  public S3BrowserViewModel? S3Browser =>
    _s3Browser;

  public bool CanLogs => HasDetailTab(DetailTab.Logs);

  public bool CanExec => HasDetailTab(DetailTab.Terminal);

  public bool CanPortForward =>
    HasSelectedRow
    && !IsPortForwardingView
    && (SelectedDescriptor?.Actions.CanPortForward == true || TargetPodName is not null);

  public bool IsPortForwardingView =>
    SelectedNavItem?.Id == ResourceCatalog.PortForwardingId;

  public bool CanStopPortForward =>
    IsPortForwardingView && HasSelectedRow;

  public bool CanCordon =>
    HasSelectedRow && SelectedDescriptor?.Actions.CanCordon == true && LeavesAvailableNode();

  public bool CanUncordon =>
    HasSelectedRow && SelectedDescriptor?.Actions.CanCordon == true;

  public bool CanDrain =>
    HasSelectedRow && SelectedDescriptor?.Actions.CanDrain == true && LeavesAvailableNode();

  public bool CanTrigger =>
    HasSelectedRow && SelectedDescriptor?.Actions.CanTrigger == true;

  public bool CanResize =>
    HasSelectedRow && SelectedDescriptor?.Actions.CanResize == true;

  public bool CanRetain =>
    HasSelectedRow && SelectedDescriptor?.Actions.CanRetain == true;

  public Func<RetainReclaimViewModel, Task>? ShowRetainReclaim { get; set; }

  public Func<DrainConfirmViewModel, Task<bool>>? ConfirmDrain { get; set; }

  public Func<LonghornAttachViewModel, Task<bool>>? ConfirmLonghornAttach { get; set; }

  public Func<LonghornDetachViewModel, Task<bool>>? ConfirmLonghornDetach { get; set; }

  public Func<LonghornBackupJobViewModel, Task<bool>>? ConfirmLonghornBackupJob { get; set; }

  public bool CanRollout =>
    HasSelectedRow && SelectedDescriptor?.Actions.CanRollout == true;

  public bool CanApprove =>
    HasSelectedRow && SelectedDescriptor?.Actions.CanApprove == true;

  public bool CanToken =>
    HasSelectedRow && SelectedDescriptor?.Actions.CanToken == true;

  public bool CanAttach =>
    HasSelectedRow && (SelectedDescriptor?.Actions.CanAttach == true || IsPodSelection);

  public bool CanAttachVolume =>
    HasSelectedRow
    && SelectedDescriptor?.Actions.CanVolumeAttach == true
    && ActionTargets.Any(row => LonghornVolume.CanAttach(row.Document));

  public bool CanDetachVolume =>
    HasSelectedRow
    && SelectedDescriptor?.Actions.CanVolumeDetach == true
    && ActionTargets.Any(row => LonghornVolume.CanDetach(row.Document));

  public bool CanReleaseVolumeForCsi =>
    HasSelectedRow
    && SelectedDescriptor?.Actions.CanVolumeDetach == true
    && ActionTargets.Any(row => LonghornAttachConflict.HasNonCsiTicket(row.RelatedLonghornAttachment));

  public bool CanScheduleBackup =>
    SelectedDescriptor?.Id == ResourceCatalog.LonghornVolumesId && ActionTargets.Count > 0;

  public bool CanCreateBackupJob =>
    SelectedDescriptor?.Id == ResourceCatalog.LonghornBackupJobsId;

  public bool CanEditBackupJob =>
    SelectedDescriptor?.Id == ResourceCatalog.LonghornBackupJobsId && ActionTargets.Count == 1;

  public bool CanRunBackupJob =>
    SelectedDescriptor?.Id == ResourceCatalog.LonghornBackupJobsId && ActionTargets.Count > 0;

  public bool CanDebug =>
    HasSelectedRow && (SelectedDescriptor?.Actions.CanDebug == true || IsPodSelection);

  public bool CanApply =>
    (SelectedResourceRef() ?? SelectedDescriptor)?.Actions.CanApply != false;

  public bool CanCreateResource =>
    CanApply
    && SelectedDescriptor is not null
    && !IsPortForwardingView
    && !IsClusterDashboard
    && !IsWorkloadsDashboard;

  public bool CanReloadYaml => HasSelectedRow;

  public bool CanApplyYaml =>
    CanApply && (HasSelectedRow || IsDirty) && !string.IsNullOrWhiteSpace(YamlText);

  public bool CanEditData =>
    IsDataEditor && (HasSelectedRow || IsDirty);

  public bool ShowEventsTab => HasDetailTab(DetailTab.Events);

  public bool ShowImagesTab => HasDetailTab(DetailTab.Images);

  public bool ShowPodsTab => HasDetailTab(DetailTab.Pods);

  public bool ShowLogsTab => HasDetailTab(DetailTab.Logs);

  public bool ShowTerminalTab => HasDetailTab(DetailTab.Terminal);

  public bool ShowHelmHistoryTab => HasDetailTab(DetailTab.History);

  public bool ShowHelmValuesTab => HasDetailTab(DetailTab.Values);

  public bool ShowHelmManifestTab => HasDetailTab(DetailTab.Manifest);

  public bool ShowPodPicker => ShowPodsTab;

  public bool ShowContainerPicker => ShowLogsTab || ShowTerminalTab || IsPodSelection;

  public bool HasContainers => Containers.Count > 0;

  public bool HasSelectedRow => SelectedRow is not null;

  public string DetailsTitle {
    get {
      var targets = ActionTargets;

      if (targets.Count > 1)
        return $"{targets.Count} {SelectedDescriptor?.Title ?? "items"} selected";

      if (SelectedRow is null)
        return "Select a resource";

      var kind = SelectedDocumentKind
        ?? SelectedResourceRef()?.Kind
        ?? SelectedDescriptor?.Kind;

      return kind is { Length: > 0 }
        ? $"{kind}  ·  {SelectedRow.Name}"
        : SelectedRow.Name;
    }
  }

  public bool IsDataEditor =>
    SelectedDescriptor?.Id is "secrets" or "configmaps";

  public bool IsClusterDashboard =>
    SelectedNavItem?.Id == ResourceCatalog.OverviewId;

  public bool IsWorkloadsDashboard =>
    SelectedNavItem?.Id == ResourceCatalog.WorkloadsOverviewId;

  public bool IsS3Browser =>
    SelectedNavItem?.Id == ResourceCatalog.S3BrowserId;

  public bool ShowsResourceSearch =>
    !IsClusterDashboard && !IsS3Browser;

  public bool IsResourceTable =>
    SelectedNavItem is not null && !IsClusterDashboard && !IsWorkloadsDashboard && !IsS3Browser;

  public string ShoulderTitle => SelectedNavItem?.Title ?? "";

  public string ShoulderRailText {
    get {
      if (IsClusterDashboard)
        return "Chat";

      return ShoulderTitle.Length > 0 ? ShoulderTitle : "Details";
    }
  }

  [ObservableProperty]
  private bool shoulderCollapsed;

  partial void OnShoulderCollapsedChanged(bool value) {
    var cfg = _configuration.Current;

    if (cfg.Layout.ShoulderCollapsed == value)
      return;

    cfg.Layout.ShoulderCollapsed = value;
    _configuration.Save(cfg);
  }

  [RelayCommand]
  private void ToggleShoulder() =>
    ShoulderCollapsed = !ShoulderCollapsed;

  public string ShoulderHint =>
    ShoulderHints.Text(SelectedNavItem?.Id, SelectedDescriptor);

  public ResourceDescriptor? SelectedDescriptor =>
    SelectedNavItem?.Descriptor ?? _workspace.FindDescriptor(SelectedNavItem?.Id ?? "");

  private string? SelectedDocumentKind =>
    SelectedRow?.Document["kind"]?.GetValue<string>();

  private string? SelectedDocumentApiVersion =>
    SelectedRow?.Document["apiVersion"]?.GetValue<string>();

  private ResourceDescriptor? SelectedResourceRef() {
    var match = _workspace.FindByGvk(SelectedDocumentApiVersion, SelectedDocumentKind);

    if (match is not null
        && match.Id != ResourceCatalog.ApplicationsId
        && match.Id != ResourceCatalog.PortForwardingId)
      return match;

    if (SelectedDescriptor is { } descriptor
        && descriptor.Id != ResourceCatalog.ApplicationsId
        && descriptor.Id != ResourceCatalog.PortForwardingId)
      return descriptor;

    return null;
  }

  public async Task<MaksIT.Results.Result> StartAsync(IClusterSession session) {
    var connected = await _workspace.ConnectAsync(session);

    if (!connected.IsSuccess)
      return connected;

    var dapr = session.HasApiGroupAsync("dapr.io");
    var longhorn = session.HasApiGroupAsync("longhorn.io");
    var cnpg = session.HasApiGroupAsync("postgresql.cnpg.io");
    await Task.WhenAll(dapr, longhorn, cnpg);
    _hasDaprCrd = dapr.Result.IsSuccess && dapr.Result.Value;
    _hasLonghornCrd = longhorn.Result.IsSuccess && longhorn.Result.Value;
    _hasCnpgCrd = cnpg.Result.IsSuccess && cnpg.Result.Value;
    RebuildNavigator();
    _syncingLayout = true;

    try {
      var items = Navigator.SelectMany(g => g.AllItems()).Select(i => i.Item).ToList();
      var savedId = _configuration.Current.Layout.SelectedNavId;
      var nav = items.FirstOrDefault(i => i.Id == savedId)
        ?? items.FirstOrDefault(i => i.Id == "pods")
        ?? items.FirstOrDefault();
      Filter = _configuration.Current.Layout.SearchFor(Name, nav?.Id);
      SelectedNavItem = nav;
    }
    finally {
      _syncingLayout = false;
    }
    _setStatus($"Connected to {Name}");
    ResumePolling();

    return MaksIT.Results.Result.Ok();
  }

  public void PausePolling() {
    _refreshTimer?.Stop();
    StopWatch();
  }

  public void ResumePolling() {
    _refreshTimer ??= CreateRefreshTimer();
    _refreshTimer.Start();
  }

  public void Dispose() {
    PausePolling();

    if (_refreshTimer is not null) {
      _refreshTimer.Tick -= OnRefreshTimerTick;
      _refreshTimer = null;
    }

    StopWatch();
    Logs.Cancel();
    Terminal.Close();
    Chat.Cancel();
    _s3Browser?.Cancel();
    Overview.Detach();

    foreach (var pf in PortForwards.ToList())
      pf.Handle.Dispose();

    PortForwards.Clear();
    _workspace.Disconnect();
  }

  public ColumnFilterViewModel FilterFor(string header) {
    if (!_columnFilters.TryGetValue(header, out var filter)) {
      filter = new ColumnFilterViewModel(header, () => OnColumnFilterChanged(header));
      _columnFilters[header] = filter;
      RestoreColumnFilter(filter);
    }

    return filter;
  }

  public void ReloadColumnFilters() {
    foreach (var filter in _columnFilters.Values)
      RestoreColumnFilter(filter);
  }

  private void RestoreColumnFilter(ColumnFilterViewModel filter) {
    var saved = _configuration.Current.Layout.FilterFor(Name, TableKey(), filter.Header);
    filter.Restore(saved ?? new SavedColumnFilter());
  }

  private void OnColumnFilterChanged(string header) {
    ApplyColumnFilters();

    if (header == "Namespace")
      SyncNamespaceFromColumnFilter();

    PersistColumnFilters();
  }

  private void ApplyColumnFilters() =>
    ApplyColumnFilters(SnapshotSelectedUids());

  private void ApplyColumnFilters(IReadOnlyList<string> keepUids) {
    var filters = _columnFilters.Values.Select(filter => filter.Model);
    var desired = new List<ResourceRow>();

    foreach (var row in _listedRows) {
      if (ResourceColumnFilter.MatchesAll(row, filters))
        desired.Add(row);
    }

    SortRows(desired);

    _syncingSelection = true;

    try {
      CollectionSync.MergeByKey(
        Rows,
        desired,
        row => row.Uid,
        static (current, incoming) => current.CopyFrom(incoming),
        matchSourceOrder: true);

      var restored = new List<ResourceRow>();

      foreach (var uid in keepUids) {
        var row = Rows.FirstOrDefault(item => string.Equals(item.Uid, uid, StringComparison.Ordinal));

        if (row is not null)
          restored.Add(row);
      }

      if (SelectedRow is null || !Rows.Contains(SelectedRow))
        SelectedRow = restored.FirstOrDefault();

      ReplaceSelectedRows(restored);
      SelectedRowsRestored?.Invoke(_selectedRows);
    }
    finally {
      _syncingSelection = false;
    }

    if (SelectedRow is not null && !IsDirty) {
      if (IsPodSelection)
        ApplyContainers(SelectedRow.Document);

      OverviewText = SelectedRow.FormatOverview(Containers);
    }

    if (SelectedRow?.Uid != _detailsUid)
      _detailsLoad = LoadDetailsAsync();

    var title = SelectedNavItem?.Title ?? "items";
    var filtered = _columnFilters.Values.Any(filter => filter.IsActive) && Rows.Count != _listedRows.Count;
    _setStatus(filtered
      ? $"{Rows.Count} of {_listedRows.Count} {title} · {Name}"
      : $"{Rows.Count} {title} · {Name}");
  }

  partial void OnSelectedNavItemChanged(NavigatorItem? value) {
    _columnFilters.Clear();

    foreach (var item in Navigator.SelectMany(g => g.AllItems()))
      item.IsSelected = item.Item.Id == value?.Id;

    OnPropertyChanged(nameof(IsDataEditor));
    NotifyActionFlags();
    OnPropertyChanged(nameof(IsClusterDashboard));
    OnPropertyChanged(nameof(IsWorkloadsDashboard));
    OnPropertyChanged(nameof(IsS3Browser));
    OnPropertyChanged(nameof(ShowsResourceSearch));
    OnPropertyChanged(nameof(IsResourceTable));
    OnPropertyChanged(nameof(ShoulderTitle));
    OnPropertyChanged(nameof(ShoulderRailText));
    OnPropertyChanged(nameof(ShoulderHint));
    NotifyDetailsUi();
    _listedRows.Clear();
    Rows.Clear();
    ClearTableSelection();

    if (!_syncingLayout) {
      var cfg = _configuration.Current;
      cfg.Layout.SelectedNavId = value?.Id;
      _configuration.Save(cfg);
      var savedSearch = cfg.Layout.SearchFor(Name, value?.Id);

      if (Filter != savedSearch) {
        _syncingLayout = true;
        Filter = savedSearch;
        _syncingLayout = false;
      }
    }

    _ = RefreshRowsAsync();
  }

  partial void OnLabelSelectorChanged(string value) =>
    _ = RefreshRowsAsync();

  partial void OnSelectedNamespaceChanged(string value) {
    if (_syncingNamespace)
      return;

    PersistSelectedNamespace(NormalizeNamespace(value));
  }

  partial void OnFilterChanged(string value) {
    if (!_syncingLayout) {
      var cfg = _configuration.Current;
      cfg.Layout.SetSearch(Name, SelectedNavItem?.Id, value);
      _configuration.Save(cfg);
    }

    _ = RefreshRowsAsync();
  }

  partial void OnSelectedRowChanged(ResourceRow? value) {
    if (_syncingSelection)
      return;

    NotifyActionFlags();
    NotifyDetailsUi();
    SyncRebindLocalPort();

    if (value?.Uid == _detailsUid)
      return;

    _detailsLoad = LoadDetailsAsync();
  }

  partial void OnSelectedDataEntryChanged(DataEntryViewModel? value) =>
    OnPropertyChanged(nameof(HasSelectedDataEntry));

  partial void OnSelectedRelatedPodChanged(ResourceRow? value) {
    if (_updatingPodContext)
      return;

    ApplyContainers(value?.Document);

    if (SelectedRow is not null)
      OverviewText = SelectedRow.FormatOverview(Containers);

    NotifyDetailsUi();
    _ = Logs.LoadAsync();
    _ = Terminal.EnsureAsync();
  }

  partial void OnSelectedContainerChanged(PodContainer? value) {
    if (_updatingPodContext)
      return;

    _ = Logs.LoadAsync();
    _ = Terminal.EnsureAsync();
  }

  partial void OnSelectedTabChanged(string value) =>
    _ = Terminal.EnsureAsync();

  partial void OnIsDirtyChanged(bool value) {
    OnPropertyChanged(nameof(CanApplyYaml));
    OnPropertyChanged(nameof(CanEditData));
  }

  partial void OnYamlTextChanged(string value) {
    if (!_loadingDetails)
      IsDirty = true;
  }

  [RelayCommand]
  private async Task RefreshRowsAsync() {
    if (_refreshBusy || SelectedNavItem is null)
      return;

    _refreshBusy = true;
    StopWatch();

    if (!IsWatchable(SelectedDescriptor))
      _lastHeavyRefresh = DateTimeOffset.UtcNow;

    try {
      if (SelectedNavItem.Id == ResourceCatalog.S3BrowserId) {
        await OpenS3BrowserAsync();
        _setStatus($"S3 Browser · {Name}");

        return;
      }

      if (SelectedNavItem.Id == ResourceCatalog.OverviewId) {
        _listedRows.Clear();
        Rows.Clear();
        // Charts only need nodes + metrics-server; paint them before the heavier pod/RS + issues scan.
        await Overview.SampleAsync(includeWorkloads: false);
        _lastUsageSample = DateTimeOffset.UtcNow;
        await Task.WhenAll(
          Overview.SampleAsync(includeWorkloads: true),
          Overview.LoadIssuesAsync());
        _lastUsageSample = DateTimeOffset.UtcNow;
        _setStatus($"Overview · {Name}");

        return;
      }

      if (SelectedNavItem.Id == ResourceCatalog.WorkloadsOverviewId) {
        Rows.Clear();
        await Workloads.LoadAsync();

        return;
      }

      if (SelectedNavItem.Id == ResourceCatalog.PortForwardingId) {
        ShowPortForwardRows();

        return;
      }

      var listed = await _workspace.ListAsync(
        SelectedNavItem.Id,
        Configuration.AllNamespaces,
        Filter,
        labelSelector: LabelSelector);
      var keepUids = SnapshotSelectedUids();
      _listedRows.Clear();

      if (!listed.IsSuccess) {
        Rows.Clear();
        _setStatus(string.Join("; ", listed.Messages));

        return;
      }

      _listedRows.AddRange(listed.Value ?? []);

      if (SelectedDescriptor?.Id == ResourceCatalog.LonghornBackupJobsId)
        await StampRecurringRunsAsync();

      foreach (var column in SelectedDescriptor?.Columns ?? [])
        FilterFor(column.Header).LoadValues(_listedRows);

      SeedNamespaceColumnFromSelection();

      ApplyColumnFilters(keepUids);
      StartWatch(SelectedDescriptor, _workspace.LastResourceVersion);
      NotifyActionFlags();
      NotifyDetailsUi();
      OnPropertyChanged(nameof(IsDataEditor));
      OnPropertyChanged(nameof(IsClusterDashboard));
      OnPropertyChanged(nameof(IsWorkloadsDashboard));
      OnPropertyChanged(nameof(IsS3Browser));
      OnPropertyChanged(nameof(ShowsResourceSearch));
      OnPropertyChanged(nameof(IsResourceTable));
    }
    finally {
      _refreshBusy = false;
    }
  }

  [RelayCommand]
  private async Task ApplyYamlAsync() {
    if (_workspace.Session is null)
      return;

    try {
      var doc = YamlFormatter.ToJsonObject(YamlText);

      if (doc is null) {
        _setStatus("YAML is empty or invalid.");

        return;
      }

      var applied = await _workspace.ApplyDocumentAsync(doc);
      _setStatus(applied.IsSuccess ? "Applied YAML." : string.Join("; ", applied.Messages));

      if (!applied.IsSuccess)
        return;

      IsDirty = false;
      _detailsUid = null;
      await RefreshRowsAsync();
      await LoadDetailsAsync();
    }
    catch (Exception ex) {
      AppLog.Write(ex);
      _setStatus(ex.Message);
    }
  }

  [RelayCommand]
  private async Task ApplyDataAsync() {
    if (_workspace.Session is null)
      return;

    var doc = _editDocument is not null
      ? ResourceDocument.Clone(_editDocument)
      : YamlFormatter.ToJsonObject(YamlText);

    if (doc is null) {
      _setStatus("Nothing to apply.");

      return;
    }

    ResourceDocument.WriteDataEntries(doc, DataEntries.Select(e => new ResourceDataEntry(e.Key, e.Value, e.IsBinary)));
    var applied = await _workspace.ApplyDocumentAsync(doc);
    _setStatus(applied.IsSuccess ? "Applied data." : string.Join("; ", applied.Messages));

    if (!applied.IsSuccess)
      return;

    IsDirty = false;
    _detailsUid = null;
    await RefreshRowsAsync();
    await LoadDetailsAsync();
  }

  [RelayCommand]
  private void AddDataEntry() {
    var entry = new DataEntryViewModel { Key = "new-key", Value = "" };
    entry.PropertyChanged += OnDataEntryPropertyChanged;
    DataEntries.Add(entry);
    SelectedDataEntry = entry;
    IsDirty = true;
  }

  [RelayCommand]
  private void NewResource() {
    if (SelectedDescriptor is null || SelectedDescriptor.Actions.CanApply == false)
      return;

    _detailsUid = null;
    ClearTableSelection();
    _editDocument = YamlFormatter.ToJsonObject(ResourceDocument.NewTemplate(SelectedDescriptor, SelectedNamespace));
    _loadingDetails = true;
    YamlText = _editDocument is null ? "" : YamlFormatter.FromJson(_editDocument);
    ReplaceDataEntries(_editDocument);
    _loadingDetails = false;
    IsDirty = true;
    _setStatus($"New {SelectedDescriptor.Kind} — edit YAML or Data, then Apply.");
  }

  [RelayCommand]
  private async Task ReloadYamlAsync() {
    _detailsUid = null;
    await LoadDetailsAsync();
  }

  [RelayCommand]
  private async Task DeleteAsync() {
    if (SelectedDescriptor?.Id == ResourceCatalog.LonghornBackupJobsId) {
      await DeleteBackupJobsAsync(force: false);

      return;
    }

    var resource = SelectedResourceRef();

    if (resource is null || resource.Actions.CanDelete == false)
      return;

    var rows = ActionTargets;
    var owned = rows.Any(IsControllerOwned);

    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.DeleteAsync(resource.ToRef(), row.Name, row.Namespace)) is not { } outcome)
      return;

    var status = outcome.Format("Deleted.", $"Deleted {outcome.Total}.");

    if (owned && outcome.Succeeded > 0)
      status += " A controller may recreate this pod — open Namespaces and force-delete the sandbox namespace.";

    _setStatus(status);
    await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task ForceDeleteAsync() {
    if (SelectedDescriptor?.Id == ResourceCatalog.LonghornBackupJobsId) {
      await DeleteBackupJobsAsync(force: true);

      return;
    }

    var resource = SelectedResourceRef();

    if (resource is null || resource.Actions.CanDelete == false)
      return;

    var rows = ActionTargets;
    var owned = rows.Any(IsControllerOwned);

    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.DeleteAsync(resource.ToRef(), row.Name, row.Namespace, force: true)) is not { } outcome)
      return;

    var status = outcome.Format("Force-deleted.", $"Force-deleted {outcome.Total}.");

    if (owned && outcome.Succeeded > 0)
      status += " A controller may recreate this pod — open Namespaces and force-delete the sandbox namespace.";

    _setStatus(status);
    await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task DeleteNamespaceAsync() {
    if (_workspace.Session is null)
      return;

    var names = DeletableNamespaceNames;

    if (names.Count == 0)
      return;

    var rows = ActionTargets
      .Where(row => names.Contains(row.Name, StringComparer.Ordinal))
      .ToList();
    var outcome = await ResourceActionBatch.RunAsync(
      rows,
      row => _workspace.Session.ForceDeleteNamespaceAsync(row.Name));
    _setStatus(outcome.Format(
      $"Force-deleted namespace {names[0]}.",
      $"Force-deleted {outcome.Total} namespaces."));

    if (names.Contains(SelectedNamespace, StringComparer.Ordinal)) {
      SelectedNamespace = Configuration.AllNamespaces;
      _columnFilters.Remove("Namespace");
    }

    await RefreshRowsAsync();
  }

  private IReadOnlyList<string> DeletableNamespaceNames =>
    SelectedDescriptor?.Kind != "Namespace"
      ? []
      : ActionTargets
        .Select(row => row.Name)
        .Where(name => !string.IsNullOrEmpty(name) && !IsProtectedNamespace(name))
        .Distinct(StringComparer.Ordinal)
        .ToList();

  private static bool IsProtectedNamespace(string name) =>
    name.Equals("default", StringComparison.OrdinalIgnoreCase)
    || name.Equals("kube-system", StringComparison.OrdinalIgnoreCase)
    || name.Equals("kube-public", StringComparison.OrdinalIgnoreCase)
    || name.Equals("kube-node-lease", StringComparison.OrdinalIgnoreCase);

  private static bool IsControllerOwned(ResourceRow row) {
    var owners = row.Document["metadata"]?["ownerReferences"] as JsonArray;

    return owners?.OfType<JsonObject>().Any(o => {
      var kind = o["kind"]?.GetValue<string>();

      return kind is "ReplicaSet" or "Deployment" or "StatefulSet" or "DaemonSet" or "Job";
    }) == true;
  }

  [RelayCommand]
  private async Task ScaleAsync() {
    var resource = SelectedResourceRef();

    if (resource is null || resource.Actions.CanScale == false)
      return;

    var replicas = ScaleReplicas;

    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.ScaleAsync(resource.ToRef(), row.Name, row.Namespace, replicas)) is not { } outcome)
      return;

    _setStatus(outcome.Format($"Scaled to {replicas}.", $"Scaled {outcome.Total} to {replicas}."));
    await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task RestartAsync() {
    var resource = SelectedResourceRef();

    if (resource is null || resource.Actions.CanRestart == false)
      return;

    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.RestartAsync(resource.ToRef(), row.Name, row.Namespace)) is not { } outcome)
      return;

    _setStatus(outcome.Format("Restarted.", $"Restarted {outcome.Total}."));
  }

  [RelayCommand]
  private async Task ResizeAsync() {
    var storage = ResizeStorage.Trim();

    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.ResizePersistentVolumeClaimAsync(row.Name, row.Namespace ?? "default", storage)) is not { } outcome)
      return;

    _setStatus(outcome.Format($"Resized to {storage}.", $"Resized {outcome.Total} to {storage}."));
    await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task RetainAsync() {
    if (_workspace.Session is null || SelectedDescriptor is null)
      return;

    RetainReclaimViewModel viewModel;

    if (SelectedDescriptor.Id == "storageclasses") {
      if (ActionTargets.Count > 1) {
        _setStatus("Retain one storage class at a time.");

        return;
      }

      if (SelectedRow is null)
        return;

      viewModel = RetainReclaimViewModel.ForStorageClass(_workspace.Session, SelectedRow.Name);
    }
    else {
      var names = ActionTargets.Select(row => row.Name).ToList();

      if (names.Count == 0)
        return;

      viewModel = RetainReclaimViewModel.ForVolumes(_workspace.Session, names);
    }

    if (ShowRetainReclaim is null)
      return;

    await ShowRetainReclaim(viewModel);

    if (viewModel.StatusText.Length > 0)
      _setStatus(viewModel.StatusText);

    if (viewModel.Changed)
      await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task PauseRolloutAsync() =>
    await SetRolloutPausedAsync(true);

  [RelayCommand]
  private async Task ResumeRolloutAsync() =>
    await SetRolloutPausedAsync(false);

  private async Task SetRolloutPausedAsync(bool paused) {
    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.PauseRolloutAsync(row.Name, row.Namespace ?? "default", paused)) is not { } outcome)
      return;

    _setStatus(outcome.Format(paused ? "Rollout paused." : "Rollout resumed.", paused ? $"Paused {outcome.Total}." : $"Resumed {outcome.Total}."));
  }

  [RelayCommand]
  private async Task RolloutHistoryAsync() {
    var row = SelectedRow;

    if (_workspace.Session is null || row is null)
      return;

    var history = await _workspace.Session.RolloutHistoryAsync(row.Name, row.Namespace ?? "default");
    _setStatus(history.IsSuccess
      ? (history.Value is { Count: > 0 } lines ? string.Join(" · ", lines) : "No rollout revisions.")
      : string.Join("; ", history.Messages));
  }

  [RelayCommand]
  private async Task UndoRolloutAsync() {
    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.UndoRolloutAsync(row.Name, row.Namespace ?? "default")) is not { } outcome)
      return;

    _setStatus(outcome.Format("Rolled back.", $"Rolled back {outcome.Total}."));
    await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task ApproveCertificateAsync() =>
    await SetCertificateApprovalAsync(true);

  [RelayCommand]
  private async Task DenyCertificateAsync() =>
    await SetCertificateApprovalAsync(false);

  private async Task SetCertificateApprovalAsync(bool approved) {
    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.SetCertificateApprovalAsync(row.Name, approved)) is not { } outcome)
      return;

    _setStatus(outcome.Format(approved ? "Approved." : "Denied.", approved ? $"Approved {outcome.Total}." : $"Denied {outcome.Total}."));
    await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task CreateTokenAsync() {
    var row = SelectedRow;

    if (_workspace.Session is null || row is null)
      return;

    var token = await _workspace.Session.CreateServiceAccountTokenAsync(row.Name, row.Namespace ?? "default");

    if (!token.IsSuccess || string.IsNullOrEmpty(token.Value)) {
      _setStatus(string.Join("; ", token.Messages));

      return;
    }

    TerminalText = token.Value;
    SelectedTab = DetailTab.Overview;
    _setStatus("Service account token created. It is shown once in the details pane.");
    OverviewText = "Token (shown once):\n" + token.Value;
  }

  [RelayCommand]
  private async Task AttachVolumeAsync() {
    if (_workspace.Session is null)
      return;

    var targets = ActionTargets.Where(row => LonghornVolume.CanAttach(row.Document)).ToList();

    if (targets.Count == 0) {
      _setStatus("The selected volume is already attached.");

      return;
    }

    var listed = await _workspace.Session.ListAsync(
      ResourceCatalog.Find(ResourceCatalog.LonghornNodesId)!.ToRef(),
      Configuration.AllNamespaces);

    if (!listed.IsSuccess || listed.Value is null) {
      _setStatus(string.Join("; ", listed.Messages));

      return;
    }

    var nodes = LonghornVolume.ReadyNodes(listed.Value);

    if (nodes.Count == 0) {
      _setStatus("No Ready Longhorn node to attach to.");

      return;
    }

    var maintenance = targets.Any(row => LonghornVolume.MaintenanceAttach(row.Document));
    var notices = new List<string>();

    if (maintenance)
      notices.Add("A ReadWriteMany volume can only be attached manually with the frontend disabled.");

    foreach (var row in targets) {
      var warning = LonghornAttachConflict.AttachWorkloadWarning(row.Document, row.RelatedLonghornAttachment);

      if (!string.IsNullOrWhiteSpace(warning) && !notices.Contains(warning, StringComparer.Ordinal))
        notices.Add(warning);
    }

    var notice = string.Join(Environment.NewLine, notices);
    var dialog = new LonghornAttachViewModel(targets.Select(row => row.Name).ToList(), nodes, maintenance, notice);

    if (ConfirmLonghornAttach is null || !await ConfirmLonghornAttach(dialog)) {
      _setStatus("Attach cancelled.");

      return;
    }

    if (string.IsNullOrWhiteSpace(dialog.SelectedNode)) {
      _setStatus("Select a node.");

      return;
    }

    var node = dialog.SelectedNode;
    var disable = dialog.DisableFrontend;
    var outcome = await ResourceActionBatch.RunAsync(
      targets,
      row => _workspace.Session.AttachLonghornVolumeAsync(row.Name, row.Namespace ?? "longhorn-system", node, disable));

    _setStatus(outcome.Format($"Attached to {node}.", $"Attached {outcome.Total} volumes to {node}."));
    await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task DetachVolumeAsync() {
    if (_workspace.Session is null)
      return;

    var targets = ActionTargets.Where(row => LonghornVolume.CanDetach(row.Document)).ToList();

    if (targets.Count == 0) {
      _setStatus("The selected volume is already detached.");

      return;
    }

    var warnings = targets
      .Select(row => LonghornVolume.PodDetachWarning(row.Document))
      .Where(warning => !string.IsNullOrWhiteSpace(warning))
      .ToList();
    var dialog = new LonghornDetachViewModel(targets.Select(row => row.Name).ToList(), string.Join(Environment.NewLine, warnings));

    if (ConfirmLonghornDetach is null || !await ConfirmLonghornDetach(dialog)) {
      _setStatus("Detach cancelled.");

      return;
    }

    var force = dialog.ForceDetach;
    var outcome = await ResourceActionBatch.RunAsync(
      targets,
      row => _workspace.Session.DetachLonghornVolumeAsync(row.Name, row.Namespace ?? "longhorn-system", force));

    _setStatus(outcome.Format("Detached.", $"Detached {outcome.Total} volumes."));
    await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task ReleaseVolumeForCsiAsync() {
    if (_workspace.Session is null)
      return;

    var targets = ActionTargets
      .Where(row => LonghornAttachConflict.HasNonCsiTicket(row.RelatedLonghornAttachment))
      .ToList();

    if (targets.Count == 0) {
      _setStatus("No longhorn-ui / longhorn-api tickets to clear on the selected volumes.");

      return;
    }

    var dialog = new LonghornDetachViewModel(
      targets.Select(row => row.Name).ToList(),
      "Clears stale UI/API attachment tickets so CSI can move the volume to the pod's node.",
      releaseForCsi: true);

    if (ConfirmLonghornDetach is null || !await ConfirmLonghornDetach(dialog)) {
      _setStatus("Release for CSI cancelled.");

      return;
    }

    var outcome = await ResourceActionBatch.RunAsync(
      targets,
      row => _workspace.Session.ReleaseLonghornVolumeForCsiAsync(row.Name, row.Namespace ?? "longhorn-system"));

    _setStatus(outcome.Format("Released for CSI.", $"Released {outcome.Total} volumes for CSI."));
    await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task ScheduleBackupAsync() =>
    await OpenBackupJobAsync(edit: false);

  [RelayCommand]
  private async Task CreateBackupJobAsync() =>
    await OpenBackupJobAsync(edit: false);

  [RelayCommand]
  private async Task EditBackupJobAsync() =>
    await OpenBackupJobAsync(edit: true);

  [RelayCommand]
  private async Task RunBackupJobAsync() {
    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.TriggerCronJobAsync(row.Name, row.Namespace ?? "longhorn-system")) is not { } outcome)
      return;

    _setStatus(outcome.Format("Job started.", $"Started {outcome.Total} jobs."));
    await StampRecurringRunsAsync();
  }

  private async Task OpenBackupJobAsync(bool edit) {
    if (_workspace.Session is null)
      return;

    var jobsListed = await _workspace.Session.ListAsync(
      ResourceCatalog.Find(ResourceCatalog.LonghornBackupJobsId)!.ToRef(),
      Configuration.AllNamespaces);
    var volumesListed = await _workspace.Session.ListAsync(
      ResourceCatalog.Find(ResourceCatalog.LonghornVolumesId)!.ToRef(),
      Configuration.AllNamespaces);

    if (!jobsListed.IsSuccess || jobsListed.Value is null || !volumesListed.IsSuccess || volumesListed.Value is null) {
      _setStatus(string.Join("; ", jobsListed.IsSuccess ? volumesListed.Messages : jobsListed.Messages));

      return;
    }

    var jobs = jobsListed.Value
      .GroupBy(JsonPath.Name, StringComparer.Ordinal)
      .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
    var editing = edit ? ActionTargets.FirstOrDefault() : null;

    if (edit && (editing is null || !jobs.ContainsKey(editing.Name))) {
      _setStatus("Select one recurring job.");

      return;
    }

    var preselected = edit
      ? new HashSet<string>(StringComparer.Ordinal)
      : ActionTargets.Select(row => row.Name).ToHashSet(StringComparer.Ordinal);
    var volumes = volumesListed.Value
      .Select(volume => new LonghornBackupVolumeChoice(volume, preselected.Contains(JsonPath.Name(volume))))
      .OrderBy(volume => volume.Name, StringComparer.Ordinal)
      .ToList();

    if (editing is not null) {
      foreach (var volume in volumes)
        volume.Selected = LonghornBackup.VolumeHasJob(volume.Document, editing.Name);
    }

    var job = editing is null ? null : jobs[editing.Name];
    var dialog = new LonghornBackupJobViewModel(
      chooseJob: editing is null && SelectedDescriptor?.Id == ResourceCatalog.LonghornVolumesId,
      jobName: editing?.Name,
      task: job is null ? "backup" : JsonPath.Text(job["spec"]?["task"]),
      cron: job is null ? LonghornBackup.Daily.Text : JsonPath.Text(job["spec"]?["cron"]),
      retain: job is null ? 7 : LonghornBackup.RetainOf(job),
      groups: job is null ? [] : LonghornBackup.GroupsOf(job),
      concurrency: job is null ? 1 : LonghornBackup.ConcurrencyOf(job),
      labels: job is null ? new Dictionary<string, string>() : LonghornBackup.MapOf(job, "labels"),
      parameters: job is null ? new Dictionary<string, string>() : LonghornBackup.MapOf(job, "parameters"),
      ns: editing?.Namespace ?? "",
      jobs: jobs,
      volumes: volumes);

    if (ConfirmLonghornBackupJob is null || !await ConfirmLonghornBackupJob(dialog)) {
      _setStatus("Recurring job cancelled.");

      return;
    }

    var saved = await SaveBackupJobAsync(dialog);

    if (!saved)
      return;

    await RefreshRowsAsync();
  }

  private async Task<bool> SaveBackupJobAsync(LonghornBackupJobViewModel dialog) {
    var session = _workspace.Session;

    if (session is null)
      return false;

    var name = dialog.Name.Trim();
    var original = dialog.OriginalName;
    var ns = dialog.JobNamespace();
    var task = dialog.SelectedTask;
    var document = LonghornBackup.JobDocument(
      name,
      ns,
      dialog.CronText.Trim(),
      task?.UsesRetain == false ? 0 : dialog.Retain,
      LonghornBackup.StoredTask(task?.Id ?? "backup", dialog.ForceCreate),
      dialog.Groups,
      task?.UsesConcurrency == false ? 1 : dialog.Concurrency,
      dialog.Labels,
      dialog.Parameters());
    var applied = await session.ApplyAsync(document, ResourceCatalog.Find(ResourceCatalog.LonghornBackupJobsId)!.ToRef());

    if (!applied.IsSuccess) {
      _setStatus(string.Join("; ", applied.Messages));

      return false;
    }

    var renaming = original.Length > 0 && !string.Equals(original, name, StringComparison.Ordinal);

    foreach (var volume in dialog.Volumes) {
      var hasNew = LonghornBackup.VolumeHasJob(volume.Document, name);
      var hasOld = renaming && LonghornBackup.VolumeHasJob(volume.Document, original);

      if (dialog.AssignsVolumes && volume.Selected && !hasNew) {
        var enabled = await session.PatchLonghornVolumeAsync(
          volume.Name,
          volume.Namespace,
          LonghornBackup.LabelPatch(hasOld ? original : null, name));

        if (!enabled.IsSuccess) {
          _setStatus(string.Join("; ", enabled.Messages));

          return false;
        }

        continue;
      }

      if (hasOld) {
        var cleared = await session.PatchLonghornVolumeAsync(volume.Name, volume.Namespace, LonghornBackup.LabelPatch(original, null));

        if (!cleared.IsSuccess) {
          _setStatus(string.Join("; ", cleared.Messages));

          return false;
        }
      }

      if ((!dialog.AssignsVolumes || !volume.Selected) && hasNew) {
        var cleared = await session.PatchLonghornVolumeAsync(volume.Name, volume.Namespace, LonghornBackup.LabelPatch(name, null));

        if (!cleared.IsSuccess) {
          _setStatus(string.Join("; ", cleared.Messages));

          return false;
        }
      }
    }

    if (!renaming) {
      _setStatus("Recurring job saved.");

      return true;
    }

    var removed = await session.DeleteAsync(
      ResourceCatalog.Find(ResourceCatalog.LonghornBackupJobsId)!.ToRef(),
      original,
      ns);

    if (!removed.IsSuccess) {
      _setStatus(string.Join("; ", removed.Messages));

      return false;
    }

    _setStatus("Recurring job renamed.");

    return true;
  }

  private async Task DeleteBackupJobsAsync(bool force) {
    if (_workspace.Session is null)
      return;

    var volumesListed = await _workspace.Session.ListAsync(
      ResourceCatalog.Find(ResourceCatalog.LonghornVolumesId)!.ToRef(),
      Configuration.AllNamespaces);

    if (!volumesListed.IsSuccess || volumesListed.Value is null) {
      _setStatus(string.Join("; ", volumesListed.Messages));

      return;
    }

    foreach (var job in ActionTargets) {
      foreach (var volume in volumesListed.Value.Where(volume => LonghornBackup.VolumeHasJob(volume, job.Name))) {
        var cleared = await _workspace.Session.PatchLonghornVolumeAsync(
          JsonPath.Name(volume),
          JsonPath.Namespace(volume) ?? "longhorn-system",
          LonghornBackup.LabelPatch(job.Name, null));

        if (!cleared.IsSuccess) {
          _setStatus(string.Join("; ", cleared.Messages));

          return;
        }
      }
    }

    var resource = SelectedResourceRef();

    if (resource is null)
      return;

    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.DeleteAsync(resource.ToRef(), row.Name, row.Namespace, force)) is not { } outcome)
      return;

    _setStatus(outcome.Format("Deleted.", $"Deleted {outcome.Total}."));
    await RefreshRowsAsync();
  }

  private async Task StampRecurringRunsAsync() {
    if (_workspace.Session is null || SelectedDescriptor?.Id != ResourceCatalog.LonghornBackupJobsId)
      return;

    var cronJobs = await _workspace.Session.ListAsync(ResourceCatalog.Find("cronjobs")!.ToRef(), "longhorn-system");
    var jobs = await _workspace.Session.ListAsync(ResourceCatalog.Find("jobs")!.ToRef(), "longhorn-system");

    if (!cronJobs.IsSuccess || !jobs.IsSuccess || cronJobs.Value is null || jobs.Value is null)
      return;

    _recurringRuns.Clear();

    foreach (var pair in LonghornBackup.Runs(cronJobs.Value, jobs.Value))
      _recurringRuns[pair.Key] = pair.Value;

    foreach (var row in _listedRows)
      ApplyRecurringRun(row);
  }

  private void ApplyRecurringRun(ResourceRow row) {
    if (SelectedDescriptor?.Id != ResourceCatalog.LonghornBackupJobsId)
      return;

    var run = _recurringRuns.TryGetValue(LonghornBackup.RunKey(row.Namespace, row.Name), out var value)
      ? value
      : new RecurringRun("Idle", "", "");
    row.SetCell("State", run.State, run.Detail);
    row.SetCell("Last Successful Run", run.LastSuccess);
  }

  [RelayCommand]
  private async Task AttachAsync() {
    if (_workspace.Session is null || SelectedRow is null)
      return;

    var pod = TargetPodName;
    var ns = TargetPodNamespace ?? "default";

    if (pod is null) {
      TerminalText = "Attach requires a pod.";
      SelectedTab = DetailTab.Terminal;

      return;
    }

    var result = await _workspace.Session.AttachAsync(pod, ns, SelectedContainer?.Name);
    Terminal.Show(result.IsSuccess ? result.Value ?? "" : string.Join("; ", result.Messages));
    Terminal.TerminalStatus = result.IsSuccess
      ? "Attached output. Reconnect opens a shell."
      : string.Join("; ", result.Messages);
    SelectedTab = DetailTab.Terminal;
  }

  [RelayCommand]
  private async Task DebugAsync() {
    if (_workspace.Session is null || SelectedRow is null)
      return;

    var pod = TargetPodName;
    var ns = TargetPodNamespace ?? "default";

    if (pod is null) {
      _setStatus("Debug requires a pod.");

      return;
    }

    var result = await _workspace.Session.AddEphemeralContainerAsync(pod, ns, DebugImage, SelectedContainer?.Name);
    _setStatus(result.IsSuccess ? $"Ephemeral container added with {DebugImage.Trim()}." : string.Join("; ", result.Messages));

    if (result.IsSuccess)
      await RefreshRowsAsync();
  }

  [RelayCommand]
  private async Task CordonAsync() {
    if (!LeavesAvailableNode()) {
      _setStatus("Cordon needs another Ready node.");

      return;
    }

    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.CordonAsync(row.Name, true)) is not { } outcome)
      return;

    _setStatus(outcome.Format("Cordoned.", $"Cordoned {outcome.Total}."));
  }

  [RelayCommand]
  private async Task UncordonAsync() {
    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.CordonAsync(row.Name, false)) is not { } outcome)
      return;

    _setStatus(outcome.Format("Uncordoned.", $"Uncordoned {outcome.Total}."));
  }

  [RelayCommand]
  private async Task DrainAsync() {
    if (_workspace.Session is null || ActionTargets.Count == 0)
      return;

    if (!LeavesAvailableNode()) {
      _setStatus("Drain needs another Ready node.");

      return;
    }

    var names = ActionTargets.Select(row => row.Name).Distinct(StringComparer.Ordinal).ToList();
    var preview = await _workspace.PreviewDrainAsync(names);

    if (!preview.IsSuccess || preview.Value is null) {
      _setStatus(string.Join("; ", preview.Messages));

      return;
    }

    var dialog = new DrainConfirmViewModel(preview.Value);
    var cfg = _configuration.Current;

    if (cfg.Ai.Enabled) {
      var plan = DrainPlan.Format(preview.Value.Nodes);
      _ = dialog.LoadAdviceAsync(ct =>
        _chat.AssessDrainAsync(
          cfg.Ai.Endpoint,
          cfg.Ai.Model,
          plan,
          ct,
          cfg.Ai.TimeoutSeconds,
          cfg.Ai.ProxyGroup));
    }

    if (ConfirmDrain is null || !await ConfirmDrain(dialog)) {
      _setStatus("Drain cancelled.");

      return;
    }

    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.DrainAsync(row.Name)) is not { } outcome)
      return;

    _setStatus(outcome.Format("Drain requested.", $"Drain requested for {outcome.Total}."));
  }

  [RelayCommand]
  private async Task TriggerCronAsync() {
    if (await RunOnSelectedAsync(row =>
          _workspace.Session!.TriggerCronJobAsync(row.Name, row.Namespace ?? "default")) is not { } outcome)
      return;

    _setStatus(outcome.Format("Job created.", $"Created {outcome.Total} jobs."));
  }

  [RelayCommand]
  private async Task StartPortForwardAsync() {
    if (_workspace.Session is null || SelectedRow is null)
      return;

    var target = await ResolvePortForwardTargetAsync();

    if (!target.IsSuccess || target.Value is null) {
      _setStatus(PortForwardRow.FailedMessage(target.Messages));

      return;
    }

    var kind = IsServiceSelection
      ? "Service"
      : IsPodSelection ? "Pod" : SelectedDescriptor?.Kind ?? "Pod";
    var saved = new PersistedPortForward {
      Context = Name,
      Kind = kind,
      Name = SelectedRow.Name,
      Namespace = target.Value.Namespace,
      PodName = target.Value.PodName,
      LocalPort = ForwardLocalPort,
      RemotePort = target.Value.RequestedPort,
      MatchLabels = ServicePortForward.StableLabels(SelectedRow.Document)
    };
    var started = await _workspace.Session.PortForwardAsync(
      target.Value.PodName,
      target.Value.Namespace,
      target.Value.ContainerPort,
      ForwardLocalPort,
      target.Value.RequestedPort,
      ResolveEndpoint(saved));

    if (!started.IsSuccess || started.Value is null) {
      _setStatus(PortForwardRow.FailedMessage(started.Messages));

      return;
    }

    var item = new PortForwardItemViewModel {
      Handle = started.Value,
      Cluster = Name,
      Uid = PortForwardRow.Uid(started.Value.LocalPort),
      Kind = kind,
      ResourceName = saved.Name,
      MatchLabels = saved.MatchLabels
    };
    PortForwards.Add(item);
    PersistStarted(item);

    if (IsPortForwardingView)
      ShowPortForwardRows();

    _setStatus(PortForwardRow.StartedMessage(started.Value));
  }

  [RelayCommand]
  private void StopPortForward(PortForwardItemViewModel? item) {
    if (item is null)
      return;

    var localPort = item.Handle.LocalPort;
    item.Handle.Dispose();
    PortForwards.Remove(item);
    PersistStopped(localPort);

    if (IsPortForwardingView)
      ShowPortForwardRows();

    _setStatus($"Stopped port-forward localhost:{localPort}.");
  }

  [RelayCommand]
  private void StopSelectedPortForward() {
    var rows = ActionTargets;

    if (rows.Count == 0)
      return;

    var stoppedPorts = new List<int>();
    var failures = new List<string>();

    foreach (var row in rows) {
      var live = PortForwards.FirstOrDefault(item => item.Uid == row.Uid);

      if (live is not null) {
        var port = live.Handle.LocalPort;
        live.Handle.Dispose();
        PortForwards.Remove(live);
        PersistStopped(port);
        stoppedPorts.Add(port);

        continue;
      }

      if (!PortForwardRow.TryLocalPort(row, out var localPort)) {
        failures.Add($"{row.Name}: not a port-forward");

        continue;
      }

      PersistStopped(localPort);
      stoppedPorts.Add(localPort);
    }

    if (IsPortForwardingView)
      ShowPortForwardRows();

    if (failures.Count == 0 && stoppedPorts.Count == 1)
      _setStatus($"Stopped port-forward localhost:{stoppedPorts[0]}.");
    else if (failures.Count == 0)
      _setStatus($"Stopped {stoppedPorts.Count} port-forwards.");
    else if (stoppedPorts.Count == 0)
      _setStatus(string.Join("; ", failures));
    else
      _setStatus($"{stoppedPorts.Count} of {rows.Count} succeeded. {string.Join("; ", failures)}");
  }

  [RelayCommand]
  private void OpenSelectedPortForward() {
    if (!IsPortForwardingView || SelectedRow is null)
      return;

    if (!PortForwardRow.TryLocalPort(SelectedRow, out var localPort))
      return;

    if (!PortForwards.Any(item => item.Handle.LocalPort == localPort)) {
      _setStatus(PortForwardRow.FailedMessage(["forward is not active"]));

      return;
    }

    var url = PortForwardRow.LocalUrl(localPort);

    try {
      Process.Start(new ProcessStartInfo {
        FileName = url,
        UseShellExecute = true
      });
    }
    catch (Exception ex) {
      _setStatus($"Could not open {url}: {ex.Message}");
    }
  }

  [RelayCommand]
  private async Task RebindSelectedPortForwardAsync() {
    if (_workspace.Session is null || SelectedRow is null || !IsPortForwardingView)
      return;

    if (!PortForwardRow.TryLocalPort(SelectedRow, out var oldPort))
      return;

    var newPort = RebindLocalPort;

    if (newPort == oldPort) {
      _setStatus($"Port-forward already listening on localhost:{oldPort}.");

      return;
    }

    if (newPort is < 1 or > 65535) {
      _setStatus(PortForwardRow.FailedMessage(["local port must be between 1 and 65535"]));

      return;
    }

    if (IsLocalPortTaken(newPort)) {
      _setStatus(PortForwardRow.FailedMessage([$"localhost:{newPort} is already in use by another port-forward"]));

      return;
    }

    var live = PortForwards.FirstOrDefault(item => item.Uid == SelectedRow.Uid)
      ?? PortForwards.FirstOrDefault(item => item.Handle.LocalPort == oldPort);

    if (live is not null)
      await RebindLiveAsync(live, oldPort, newPort);
    else
      await RebindPersistedAsync(oldPort, newPort);
  }

  [RelayCommand(CanExecute = nameof(CanBrowseFiles))]
  private void BrowseFiles() {
    if (SelectedRow is null)
      return;

    VolumeFilesRequested?.Invoke(new VolumeFilesViewModel(_workspace, SelectedRow, SelectedDescriptor?.Kind));
  }

  private async Task OpenS3BrowserAsync() {
    if (_workspace.Session is null)
      return;

    if (_s3Browser is null) {
      _s3Browser = new S3BrowserViewModel(_workspace.Session, "longhorn-system");
      OnPropertyChanged(nameof(S3Browser));
    }

    if (_s3Ready)
      return;

    _s3Ready = true;
    await _s3Browser.LoadCommand.ExecuteAsync(null);
  }

  private void SeedNamespaceColumnFromSelection() {
    if (!_columnFilters.TryGetValue("Namespace", out var filter))
      return;

    var ns = NormalizeNamespace(SelectedNamespace);

    if (ns == Configuration.AllNamespaces)
      return;

    if (!filter.Values.Any(value => string.Equals(value.Value, ns, StringComparison.Ordinal)))
      return;

    filter.IncludeOnly(ns);
  }

  private void SyncNamespaceFromColumnFilter() {
    if (!_columnFilters.TryGetValue("Namespace", out var filter))
      return;

    var distinct = filter.Values.Select(value => value.Value).ToList();
    var scope = ResourceColumnFilter.Scope(filter.Model, distinct);

    if (string.Equals(SelectedNamespace, scope, StringComparison.Ordinal))
      return;

    _syncingNamespace = true;
    SelectedNamespace = scope;
    _syncingNamespace = false;
    PersistSelectedNamespace(scope);
  }

  private void PersistSelectedNamespace(string ns) {
    var cfg = _configuration.Current;

    if (string.Equals(cfg.NamespaceFor(Name), ns, StringComparison.Ordinal)
        && string.Equals(cfg.ActiveContext, Name, StringComparison.Ordinal))
      return;

    cfg.SetNamespace(Name, ns);
    _configuration.Save(cfg);
  }

  private string TableKey() =>
    LayoutSettings.ResourceTable(SelectedNavItem?.Id);

  private void PersistColumnFilters() {
    if (_syncingLayout)
      return;

    var map = new Dictionary<string, SavedColumnFilter>(StringComparer.Ordinal);

    foreach (var (header, filter) in _columnFilters)
      map[header] = filter.Snapshot();

    var cfg = _configuration.Current;
    cfg.Layout.SetFilters(Name, TableKey(), map);
    _configuration.Save(cfg);
  }

  private void SortRows(List<ResourceRow> rows) {
    var sort = _configuration.Current.Layout.SortFor(Name, TableKey());

    if (sort is null)
      return;

    var comparer = new ResourceRowComparer(sort.Header);
    var descending = string.Equals(sort.Direction, "Descending", StringComparison.OrdinalIgnoreCase);
    rows.Sort((left, right) => {
      var cmp = comparer.Compare(left, right);

      return descending ? -cmp : cmp;
    });
  }

  private static string NormalizeNamespace(string? value) =>
    string.IsNullOrWhiteSpace(value) ? Configuration.AllNamespaces : value;

  private void RebuildNavigator() {
    Navigator.Clear();

    foreach (var section in ResourceCatalog.Sections) {
      if (section == ResourceCatalog.Dapr && !_hasDaprCrd)
        continue;

      if (section == ResourceCatalog.Longhorn && !_hasLonghornCrd)
        continue;

      if (section == ResourceCatalog.CloudNativePG && !_hasCnpgCrd)
        continue;

      var sectionItems = _workspace.Navigator.Where(i => i.Section == section).ToList();

      if (section == ResourceCatalog.CustomResources) {
        var definitions = sectionItems
          .Where(i => i.Descriptor?.Kind == "CustomResourceDefinition")
          .Select(ToNavItem)
          .ToList();
        var groups = ResourceCatalog.GroupCustomResources(sectionItems.Select(i => i.Descriptor).OfType<ResourceDescriptor>())
          .Select(g => CreateNavGroup(
            g.Group,
            $"{section}/{g.Group}",
            g.Kinds.Select(d => sectionItems.First(i => i.Id == d.Id)).Select(ToNavItem).ToList(),
            [],
            topLevel: false))
          .ToList();

        if (definitions.Count == 0 && groups.Count == 0)
          continue;

        Navigator.Add(CreateNavGroup(section, section, definitions, groups));

        continue;
      }

      var items = sectionItems
        .OrderBy(i => i.IsSpecial ? 0 : 1)
        .ThenBy(i => i.Title)
        .Select(ToNavItem)
        .ToList();

      if (items.Count == 0)
        continue;

      Navigator.Add(CreateNavGroup(section, section, items, []));
    }
  }

  private NavGroupViewModel CreateNavGroup(
    string section,
    string path,
    IReadOnlyList<NavItemViewModel> items,
    IReadOnlyList<NavGroupViewModel> groups,
    bool topLevel = true) {
    var group = new NavGroupViewModel {
      Section = section,
      Path = path,
      IconData = topLevel ? NavigatorIcons.Path(section) : "",
      Items = items,
      Groups = groups,
      ExpandedChanged = PersistNavigatorExpanded
    };
    group.IsExpanded = _configuration.Current.IsNavigatorExpanded(path);

    return group;
  }

  [RelayCommand]
  private void CollapseNavigator() {
    foreach (var group in Navigator)
      CollapseGroup(group);

    if (Navigator.Count > 0)
      PersistNavigatorExpanded(Navigator[0]);
  }

  private static void CollapseGroup(NavGroupViewModel group) {
    group.IsExpanded = false;

    foreach (var child in group.Groups)
      CollapseGroup(child);
  }

  private void PersistNavigatorExpanded(NavGroupViewModel _) {
    var cfg = _configuration.Current;
    cfg.SetNavigatorExpanded(SnapshotExpanded(Navigator));
    _configuration.Save(cfg);
  }

  private static Dictionary<string, bool> SnapshotExpanded(IEnumerable<NavGroupViewModel> groups) {
    var map = new Dictionary<string, bool>(StringComparer.Ordinal);
    void Walk(NavGroupViewModel group) {
      map[group.Path] = group.IsExpanded;

      foreach (var child in group.Groups)
        Walk(child);
    }

    foreach (var group in groups)
      Walk(group);

    return map;
  }

  public IReadOnlyList<string> CaptureNavIds() {
    var ids = new List<string>();

    foreach (var item in Navigator.SelectMany(group => group.AllItems())) {
      if (item.Item.Id.StartsWith("crd:", StringComparison.Ordinal))
        continue;

      if (!ids.Contains(item.Item.Id, StringComparer.Ordinal))
        ids.Add(item.Item.Id);
    }

    return ids;
  }

  public bool TrySelectNav(string id) {
    foreach (var group in Navigator) {
      if (SelectIn(group, id))
        return true;
    }

    return false;
  }

  public async Task WaitUntilQuietAsync(int timeoutMilliseconds) {
    var start = Environment.TickCount64;

    while (true) {
      var details = _detailsLoad;

      if (!_refreshBusy && details.IsCompleted) {
        // Accessing Exception marks a faulted load as observed, so the finalizer does not crash the process.
        _ = details.Exception;

        return;
      }

      if (Environment.TickCount64 - start > timeoutMilliseconds)
        return;

      await Task.WhenAny(details, Task.Delay(50));
    }
  }

  private bool SelectIn(NavGroupViewModel group, string id) {
    foreach (var item in group.Items) {
      if (!string.Equals(item.Item.Id, id, StringComparison.Ordinal))
        continue;

      group.IsExpanded = true;
      SelectedNavItem = item.Item;

      return true;
    }

    foreach (var child in group.Groups) {
      if (!SelectIn(child, id))
        continue;

      group.IsExpanded = true;

      return true;
    }

    return false;
  }

  private void OpenWorkloadKind(string id) {
    var item = Navigator.SelectMany(group => group.AllItems()).Select(item => item.Item).FirstOrDefault(item => item.Id == id);

    if (item is not null)
      SelectedNavItem = item;
  }

  private NavItemViewModel ToNavItem(NavigatorItem item) =>
    new() { Item = item, Select = selected => SelectedNavItem = selected };

  private async Task LoadDetailsAsync() {
    var row = SelectedRow;

    if (row is null) {
      if (IsDirty)
        return;

      _detailsUid = null;
      _editDocument = null;
      SetYaml("");
      OverviewText = "";
      EventsText = "";
      Logs.Clear();
      TerminalText = "";
      Terminal.Release("Select a pod to open a shell.");
      ReplaceDataEntries(null);
      ReplaceRelatedPods([]);
      ApplyNodeImages(null);
      ApplyContainers(null);
      Helm.Clear();
      NotifyDetailsUi();

      return;
    }

    _detailsUid = row.Uid;
    var document = row.Document;
    var resource = SelectedResourceRef();

    if (SelectedNavItem?.Id == ResourceCatalog.HelmChartsId) {
      Helm.Clear();
      ReplaceDataEntries(null);
      ReplaceRelatedPods([]);
      ApplyNodeImages(null);
      ApplyContainers(null);
      var releases = JsonPath.Text(row.Document["releases"]);
      OverviewText = string.IsNullOrWhiteSpace(releases)
        ? row.FormatOverview()
        : row.FormatOverview() + "\n\nReleases:\n" + releases;
      EventsText = "";
      SetYaml("");
      NotifyDetailsUi();

      return;
    }

    if (SelectedNavItem?.Id == ResourceCatalog.HelmReleasesId) {
      ReplaceDataEntries(null);
      ReplaceRelatedPods([]);
      ApplyNodeImages(null);
      ApplyContainers(null);
      await Helm.LoadAsync(row);

      if (!DetailsStillCurrent(row))
        return;

      NotifyDetailsUi();

      return;
    }

    Helm.Clear();

    if (resource is not null && _workspace.Session is not null) {
      var got = await _workspace.Session.GetAsync(resource.ToRef(), row.Name, row.Namespace);

      if (!DetailsStillCurrent(row))
        return;

      if (got.IsSuccess && got.Value is not null)
        document = got.Value;
    }

    _editDocument = ResourceDocument.PrepareForEdit(document);
    SetYaml(YamlFormatter.FromJson(_editDocument));
    ReplaceDataEntries(_editDocument);

    IReadOnlyList<ResourceRow> related = [];

    if (ShowPodsTab) {
      var listed = await _workspace.RelatedPodsAsync(row);

      if (!DetailsStillCurrent(row))
        return;

      related = listed.IsSuccess ? listed.Value ?? [] : [];
    }

    ReplaceRelatedPods(related);

    if (ShowImagesTab)
      await LoadNodeImagesAsync(row, document);
    else
      ApplyNodeImages(null);

    if (!DetailsStillCurrent(row))
      return;

    var podDocument = IsPodSelection ? document : SelectedRelatedPod?.Document;
    ApplyContainers(podDocument);
    ApplyServiceForwardPorts(document);
    OverviewText = row.FormatOverview(Containers);
    var events = await _workspace.EventsForAsync(row);

    if (!DetailsStillCurrent(row))
      return;

    EventsText = events.IsSuccess
      ? string.Join('\n', (events.Value ?? []).Select(e => $"{e.Cells.GetValueOrDefault("Type")} {e.Cells.GetValueOrDefault("Reason")} {e.Cells.GetValueOrDefault("Message")}"))
      : string.Join("; ", events.Messages);
    NotifyDetailsUi();
    await Logs.LoadAsync();
    await Terminal.EnsureAsync();
  }

  private async Task LoadNodeImagesAsync(ResourceRow row, JsonObject document) {
    var listed = await _workspace.NodeImagesAsync(document);

    if (!DetailsStillCurrent(row))
      return;

    ApplyNodeImages(listed.IsSuccess ? listed.Value : null);

    if (!listed.IsSuccess)
      NodeImagesCaption = string.Join("; ", listed.Messages);
  }

  private void ApplyNodeImages(NodeImageReport? report) {
    NodeImages.Clear();

    if (report is null) {
      NodeImagesCaption = "";

      return;
    }

    foreach (var image in report.Images)
      NodeImages.Add(image);

    NodeImagesCaption = report.Caption;
  }

  private bool DetailsStillCurrent(ResourceRow row) =>
    SelectedRow is not null && string.Equals(SelectedRow.Uid, row.Uid, StringComparison.Ordinal);

  private void SetYaml(string yaml) {
    _loadingDetails = true;
    YamlText = yaml;
    _loadingDetails = false;
    IsDirty = false;
  }

  private void ReplaceDataEntries(JsonObject? document) {
    foreach (var entry in DataEntries)
      entry.PropertyChanged -= OnDataEntryPropertyChanged;

    var keepKey = SelectedDataEntry?.Key;
    DataEntries.Clear();

    if (document is null) {
      SelectedDataEntry = null;
      OnPropertyChanged(nameof(HasSelectedDataEntry));

      return;
    }

    foreach (var entry in ResourceDocument.ReadDataEntries(document)) {
      var vm = new DataEntryViewModel {
        Key = entry.Key,
        Value = entry.Value,
        IsBinary = entry.IsBinary
      };
      vm.PropertyChanged += OnDataEntryPropertyChanged;
      DataEntries.Add(vm);
    }

    SelectedDataEntry = DataEntries.FirstOrDefault(e => e.Key == keepKey)
      ?? DataEntries.FirstOrDefault();
    OnPropertyChanged(nameof(HasSelectedDataEntry));
  }

  private void OnDataEntryPropertyChanged(object? sender, PropertyChangedEventArgs e) {
    if (e.PropertyName is nameof(DataEntryViewModel.Key)
        or nameof(DataEntryViewModel.Value)
        or nameof(DataEntryViewModel.IsBinary))
      IsDirty = true;
  }

  private void ReplaceRelatedPods(IReadOnlyList<ResourceRow> pods) {
    _updatingPodContext = true;
    var keep = SelectedRelatedPod?.Name;
    RelatedPods.Clear();

    foreach (var pod in pods)
      RelatedPods.Add(pod);

    SelectedRelatedPod = RelatedPods.FirstOrDefault(p => p.Name == keep)
      ?? RelatedPods.FirstOrDefault();
    _updatingPodContext = false;
  }

  private void ApplyContainers(JsonObject? pod) {
    _updatingPodContext = true;
    var keep = SelectedContainer?.Name;
    Containers.Clear();

    foreach (var container in JsonPath.ListPodContainers(pod))
      Containers.Add(container);

    SelectedContainer = Containers.FirstOrDefault(c => c.Name == keep)
      ?? Containers.FirstOrDefault(c => c.Kind == "Container")
      ?? Containers.FirstOrDefault();
    _updatingPodContext = false;
    OnPropertyChanged(nameof(HasContainers));
  }

  private void ShowPortForwardRows(string? keepUid = null) {
    var keepUids = SnapshotSelectedUids().ToList();

    if (keepUid is not null && !keepUids.Contains(keepUid, StringComparer.Ordinal))
      keepUids.Add(keepUid);

    var livePorts = PortForwards.Select(item => item.Handle.LocalPort).ToHashSet();
    _listedRows.Clear();

    foreach (var item in PortForwards)
      _listedRows.Add(PortForwardRow.From(item.Handle, item.Uid));

    foreach (var saved in _configuration.Current.Forwards.For(Name)) {
      if (livePorts.Contains(saved.LocalPort))
        continue;

      _listedRows.Add(PortForwardRow.FromPersisted(saved, "Failed"));
    }

    foreach (var column in ResourceCatalog.PortForwardingDescriptor.Columns)
      FilterFor(column.Header).LoadValues(_listedRows);

    ApplyColumnFilters(keepUids);
    NotifyActionFlags();
    NotifyDetailsUi();
  }

  public async Task<PortForwardRestoreSummary> RestorePortForwardsAsync() {
    var saved = _configuration.Current.Forwards.For(Name);

    if (saved.Count == 0)
      return new PortForwardRestoreSummary(0, []);

    var restored = 0;
    var failures = new List<string>();

    foreach (var item in saved) {
      if (PortForwards.Any(live => live.Handle.LocalPort == item.LocalPort)) {
        restored++;

        continue;
      }

      var opened = await OpenPersistedPortForwardAsync(item);

      if (opened.IsSuccess)
        restored++;
      else
        failures.Add($"localhost:{item.LocalPort} ({string.Join("; ", opened.Messages)})");
    }

    if (IsPortForwardingView)
      ShowPortForwardRows();

    return new PortForwardRestoreSummary(restored, failures);
  }

  private async Task<Result> OpenPersistedPortForwardAsync(PersistedPortForward saved) {
    if (_workspace.Session is null)
      return Result.ServiceUnavailable("not connected");

    var resolved = await ResolveOwnedTargetAsync(saved);

    if (!resolved.IsSuccess || resolved.Value is null)
      return resolved.ToResult();

    saved.PodName = resolved.Value.PodName;
    saved.Namespace = resolved.Value.Namespace;
    var started = await _workspace.Session.PortForwardAsync(
      resolved.Value.PodName,
      resolved.Value.Namespace,
      resolved.Value.ContainerPort,
      saved.LocalPort,
      resolved.Value.RequestedPort,
      ResolveEndpoint(saved));

    if (!started.IsSuccess || started.Value is null)
      return started.ToResult();

    var item = new PortForwardItemViewModel {
      Handle = started.Value,
      Cluster = Name,
      Uid = PortForwardRow.Uid(started.Value.LocalPort),
      Kind = string.IsNullOrWhiteSpace(saved.Kind) ? "Pod" : saved.Kind,
      ResourceName = saved.Name,
      MatchLabels = saved.MatchLabels
    };
    PortForwards.Add(item);
    PersistStarted(item);

    return Result.Ok();
  }

  private Func<CancellationToken, Task<Result<PortForwardEndpoint>>> ResolveEndpoint(PersistedPortForward saved) =>
    async _ => {
      var resolved = await ResolveOwnedTargetAsync(saved);

      if (!resolved.IsSuccess || resolved.Value is null)
        return new Result<PortForwardEndpoint>(null, false, resolved.Messages, resolved.StatusCode);

      saved.PodName = resolved.Value.PodName;
      saved.Namespace = resolved.Value.Namespace;

      return Result<PortForwardEndpoint>.Ok(new PortForwardEndpoint(
        resolved.Value.PodName,
        resolved.Value.Namespace,
        resolved.Value.ContainerPort));
    };

  private async Task<Result<PortForwardTarget>> ResolveOwnedTargetAsync(PersistedPortForward saved) {
    var ns = string.IsNullOrWhiteSpace(saved.Namespace) ? "default" : saved.Namespace;

    if (string.Equals(saved.Kind, "Service", StringComparison.OrdinalIgnoreCase))
      return await ResolvePersistedServiceAsync(saved, ns);

    var descriptor = ResourceCatalog.BuiltIns.FirstOrDefault(d =>
      d.Kind.Equals(saved.Kind, StringComparison.OrdinalIgnoreCase));

    if (descriptor is not null
        && !string.Equals(saved.Kind, "Pod", StringComparison.OrdinalIgnoreCase)) {
      var got = await _workspace.Session!.GetAsync(descriptor.ToRef(), saved.Name, ns);

      if (!got.IsSuccess || got.Value is null)
        return new Result<PortForwardTarget>(null, false, got.Messages, got.StatusCode);

      RememberLabels(saved, got.Value);
      var listed = await _workspace.RelatedPodsAsync(ResourceRow.From(got.Value, descriptor));

      if (!listed.IsSuccess)
        return new Result<PortForwardTarget>(null, false, listed.Messages, listed.StatusCode);

      var picked = ServicePortForward.PickRunning(listed.Value ?? [], saved.PodName, saved.MatchLabels);

      if (picked is null)
        return Result<PortForwardTarget>.NotFound(null, "No running pods match this port-forward.");

      return Result<PortForwardTarget>.Ok(
        new PortForwardTarget(picked.Name, picked.Namespace ?? ns, saved.RemotePort, saved.RemotePort));
    }

    return await ResolvePersistedPodAsync(saved, ns);
  }

  private async Task<Result<PortForwardTarget>> ResolvePersistedServiceAsync(PersistedPortForward saved, string ns) {
    var services = ResourceCatalog.Find("services")!;
    var got = await _workspace.Session!.GetAsync(services.ToRef(), saved.Name, ns);

    if (!got.IsSuccess || got.Value is null)
      return new Result<PortForwardTarget>(null, false, got.Messages, got.StatusCode);

    RememberLabels(saved, got.Value);
    var owner = ResourceRow.From(got.Value, services);
    var listed = await _workspace.RelatedPodsAsync(owner);

    if (!listed.IsSuccess)
      return new Result<PortForwardTarget>(null, false, listed.Messages, listed.StatusCode);

    var preferred = (listed.Value ?? []).FirstOrDefault(p =>
      string.Equals(p.Name, saved.PodName, StringComparison.Ordinal));

    return ServicePortForward.Resolve(got.Value, listed.Value ?? [], preferred, saved.RemotePort);
  }

  private async Task<Result<PortForwardTarget>> ResolvePersistedPodAsync(PersistedPortForward saved, string ns) {
    var pods = ResourceCatalog.Find("pods")!;
    var preferredName = string.IsNullOrWhiteSpace(saved.PodName) ? saved.Name : saved.PodName;
    var got = await _workspace.Session!.GetAsync(pods.ToRef(), preferredName, ns);

    if (got.IsSuccess && got.Value is not null) {
      RememberLabels(saved, got.Value);
      var row = ResourceRow.From(got.Value, pods);

      if (string.Equals(PodStatus.Of(got.Value), "Running", StringComparison.OrdinalIgnoreCase))
        return Result<PortForwardTarget>.Ok(
          new PortForwardTarget(row.Name, row.Namespace ?? ns, saved.RemotePort, saved.RemotePort));
    }

    if (saved.MatchLabels is not { Count: > 0 }) {
      if (!got.IsSuccess)
        return new Result<PortForwardTarget>(null, false, got.Messages, got.StatusCode);

      return Result<PortForwardTarget>.NotFound(null, "No running pods match this port-forward.");
    }

    var listed = await _workspace.Session.ListAsync(pods.ToRef(), ns);

    if (!listed.IsSuccess)
      return new Result<PortForwardTarget>(null, false, listed.Messages, listed.StatusCode);

    var rows = (listed.Value ?? []).Select(item => ResourceRow.From(item, pods)).ToList();
    var picked = ServicePortForward.PickRunning(rows, preferredName, saved.MatchLabels);

    if (picked is null)
      return Result<PortForwardTarget>.NotFound(null, "No running pods match this port-forward.");

    RememberLabels(saved, picked.Document);

    return Result<PortForwardTarget>.Ok(
      new PortForwardTarget(picked.Name, picked.Namespace ?? ns, saved.RemotePort, saved.RemotePort));
  }

  private static void RememberLabels(PersistedPortForward saved, JsonObject? document) {
    if (saved.MatchLabels is { Count: > 0 })
      return;

    saved.MatchLabels = ServicePortForward.StableLabels(document);
  }

  private void PersistStarted(PortForwardItemViewModel item) {
    var cfg = _configuration.Current;
    cfg.Forwards.Upsert(item.ToPersisted());
    _configuration.Save(cfg);
  }

  private void PersistStopped(int localPort) {
    var cfg = _configuration.Current;
    cfg.Forwards.Remove(Name, localPort);
    _configuration.Save(cfg);
  }

  private async Task RebindLiveAsync(PortForwardItemViewModel live, int oldPort, int newPort) {
    var previous = live.Handle;
    var resolve = ResolveEndpoint(live.ToPersisted());
    previous.Dispose();
    var started = await _workspace.Session!.PortForwardAsync(
      previous.PodName,
      previous.Namespace,
      previous.ContainerPort,
      newPort,
      previous.RequestedPort,
      resolve);

    if (!started.IsSuccess || started.Value is null) {
      await RollbackLiveAsync(live, previous, oldPort, resolve);
      ShowPortForwardRows(live.Uid);
      _setStatus(PortForwardRow.FailedMessage(started.Messages));

      return;
    }

    live.Handle = started.Value;
    live.Uid = PortForwardRow.Uid(newPort);
    PersistRebind(oldPort, live);
    _rebindUid = live.Uid;
    RebindLocalPort = newPort;
    ShowPortForwardRows(live.Uid);
    _setStatus(PortForwardRow.ReboundMessage(oldPort, started.Value));
  }

  private async Task RollbackLiveAsync(
    PortForwardItemViewModel live,
    PortForwardHandle previous,
    int oldPort,
    Func<CancellationToken, Task<Result<PortForwardEndpoint>>> resolve) {
    var rollback = await _workspace.Session!.PortForwardAsync(
      previous.PodName,
      previous.Namespace,
      previous.ContainerPort,
      oldPort,
      previous.RequestedPort,
      resolve);

    if (!rollback.IsSuccess || rollback.Value is null) {
      PortForwards.Remove(live);

      return;
    }

    live.Handle = rollback.Value;
    live.Uid = PortForwardRow.Uid(oldPort);
  }

  private async Task RebindPersistedAsync(int oldPort, int newPort) {
    var saved = _configuration.Current.Forwards.For(Name)
      .FirstOrDefault(item => item.LocalPort == oldPort);

    if (saved is null)
      return;

    var cfg = _configuration.Current;
    cfg.Forwards.Remove(Name, oldPort);
    saved.LocalPort = newPort;
    cfg.Forwards.Upsert(saved);
    _configuration.Save(cfg);

    var opened = await OpenPersistedPortForwardAsync(saved);
    _rebindUid = PortForwardRow.Uid(newPort);
    RebindLocalPort = newPort;
    ShowPortForwardRows(_rebindUid);

    if (!opened.IsSuccess) {
      _setStatus(PortForwardRow.FailedMessage(opened.Messages));

      return;
    }

    var rebound = PortForwards.FirstOrDefault(item => item.Handle.LocalPort == newPort);
    _setStatus(rebound is null
      ? $"Port-forward rebound to localhost:{newPort}."
      : PortForwardRow.ReboundMessage(oldPort, rebound.Handle));
  }

  private void PersistRebind(int oldPort, PortForwardItemViewModel item) {
    var cfg = _configuration.Current;
    cfg.Forwards.Remove(Name, oldPort);
    cfg.Forwards.Upsert(item.ToPersisted());
    _configuration.Save(cfg);
  }

  private bool IsLocalPortTaken(int localPort) =>
    PortForwards.Any(item => item.Handle.LocalPort == localPort)
    || _configuration.Current.Forwards.For(Name).Any(item => item.LocalPort == localPort);

  private void SyncRebindLocalPort() {
    if (!IsPortForwardingView || SelectedRow is null || !PortForwardRow.TryLocalPort(SelectedRow, out var port)) {
      _rebindUid = null;

      return;
    }

    if (SelectedRow.Uid == _rebindUid)
      return;

    _rebindUid = SelectedRow.Uid;
    RebindLocalPort = port;
  }

  private async Task<Result<PortForwardTarget>> ResolvePortForwardTargetAsync() {
    var ns = TargetPodNamespace ?? SelectedRow?.Namespace ?? "default";

    if (!IsServiceSelection) {
      var pod = TargetPodName;

      if (pod is null) {
        var message = ShowPodsTab
          ? "Select a pod in the details pane, then port-forward."
          : "Port-forward requires a pod.";

        return Result<PortForwardTarget>.BadRequest(null, message);
      }

      return Result<PortForwardTarget>.Ok(new PortForwardTarget(pod, ns, ForwardContainerPort));
    }

    var related = RelatedPods.Count > 0
      ? RelatedPods.ToList()
      : [];

    if (related.Count == 0 && SelectedRow is not null) {
      var listed = await _workspace.RelatedPodsAsync(SelectedRow);

      if (!listed.IsSuccess)
        return new Result<PortForwardTarget>(null, false, listed.Messages, listed.StatusCode);

      related = (listed.Value ?? []).ToList();
      ReplaceRelatedPods(related);
    }

    return ServicePortForward.Resolve(SelectedRow!.Document, related, SelectedRelatedPod, ForwardContainerPort);
  }

  private void ApplyServiceForwardPorts(JsonObject? document) {
    if (!IsServiceSelection)
      return;

    var port = ServicePortForward.DefaultPort(document);

    if (port is null)
      return;

    ForwardContainerPort = port.Value;
    ForwardLocalPort = port.Value;
  }

  private bool IsServiceSelection =>
    SelectedDescriptor?.Kind == "Service"
    || ServicePortForward.IsService(SelectedRow?.Document);

  private bool IsPodSelection =>
    SelectedDescriptor?.Kind == "Pod"
    || SelectedNavItem?.Id is ResourceCatalog.DaprSidecarsId or ResourceCatalog.DaprControlPlaneId
    || string.Equals(SelectedRow?.Document["kind"]?.GetValue<string>(), "Pod", StringComparison.OrdinalIgnoreCase);

  private string ChatOverview() {
    if (!IsClusterDashboard)
      return OverviewText;

    var issues = Overview.IssueSummary();

    if (string.IsNullOrWhiteSpace(OverviewText))
      return issues;

    return OverviewText + Environment.NewLine + Environment.NewLine + issues;
  }

  private ClusterChatSelection ChatSelection() =>
    new() {
      ContextName = Name,
      Namespace = SelectedNamespace,
      Kind = SelectedDocumentKind ?? SelectedResourceRef()?.Kind ?? SelectedDescriptor?.Kind,
      ResourceName = SelectedRow?.Name,
      PodName = TargetPodName,
      ContainerName = SelectedContainer?.Name,
      Overview = ChatOverview(),
      Events = EventsText,
      LogText = Logs.LogsText,
      Targets = ActionTargets,
      DescriptorTitle = SelectedDescriptor?.Title,
      RelatedPodName = SelectedRelatedPod?.Name,
      DocumentKind = SelectedDocumentKind ?? SelectedResourceRef()?.Kind
    };

  private PodShellTarget CurrentShellTarget() =>
    new() {
      PodName = TargetPodName,
      Namespace = TargetPodNamespace,
      ContainerName = SelectedContainer?.Name,
      NeedsPodPicker = ShowPodsTab
    };

  private PodLogTarget CurrentLogTarget() =>
    new() {
      Enabled = ShowLogsTab,
      NeedsPodPicker = ShowPodsTab,
      PodName = TargetPodName,
      Namespace = TargetPodNamespace,
      ContainerName = SelectedContainer?.Name,
      NeedsContainer = Containers.Count > 1 && SelectedContainer is null
    };

  private string? TargetPodName =>
    IsPodSelection ? SelectedRow?.Name : SelectedRelatedPod?.Name;

  private string? TargetPodNamespace =>
    IsPodSelection ? SelectedRow?.Namespace : SelectedRelatedPod?.Namespace ?? SelectedRow?.Namespace;

  private bool HasDetailTab(string tab) {
    var tabs = IsPodSelection
      ? ResourceCatalog.Find("pods")?.DetailTabs
      : SelectedDescriptor?.DetailTabs;

    return tabs?.Contains(tab) == true;
  }

  public void ReplaceSelectedRows(IEnumerable<ResourceRow> rows) {
    var selected = rows.DistinctBy(row => row.Uid).ToList();
    _selectedRows = selected;
    _selectedUids.Clear();
    _selectedUids.AddRange(selected.Select(row => row.Uid));
    OnPropertyChanged(nameof(SelectedRows));
    OnPropertyChanged(nameof(DetailsTitle));
    NotifyActionFlags();
  }

  private IReadOnlyList<ResourceRow> ActionTargets =>
    ResourceActionBatch.Targets(_selectedRows, SelectedRow);

  private bool LeavesAvailableNode() =>
    NodeScheduling.LeavesAvailableNode(
      _listedRows.Select(row => row.Document),
      ActionTargets.Select(row => row.Name));

  private IReadOnlyList<string> SnapshotSelectedUids() {
    if (_selectedUids.Count > 0)
      return [.. _selectedUids];

    return SelectedRow is null ? [] : [SelectedRow.Uid];
  }

  private void ClearTableSelection() {
    ReplaceSelectedRows([]);
    SelectedRow = null;
    SelectedRowsRestored?.Invoke([]);
  }

  public void EnsureRowSelected() {
    if (!IsResourceTable || Rows.Count == 0)
      return;

    var row = SelectedRow is not null && Rows.Contains(SelectedRow) ? SelectedRow : Rows[0];
    var load = SelectedRow is null || row.Uid != _detailsUid;
    _syncingSelection = true;

    try {
      SelectedRow = row;
      ReplaceSelectedRows([row]);
      SelectedRowsRestored?.Invoke(_selectedRows);
    }
    finally {
      _syncingSelection = false;
    }

    if (load)
      _detailsLoad = LoadDetailsAsync();
  }

  private async Task<ResourceActionBatchOutcome?> RunOnSelectedAsync(Func<ResourceRow, Task<Result>> action) {
    if (_workspace.Session is null || ActionTargets.Count == 0)
      return null;

    return await ResourceActionBatch.RunAsync(ActionTargets, action);
  }

  private void NotifyActionFlags() {
    OnPropertyChanged(nameof(CanDelete));
    OnPropertyChanged(nameof(CanForceDelete));
    OnPropertyChanged(nameof(CanDeleteNamespace));
    OnPropertyChanged(nameof(CanScale));
    OnPropertyChanged(nameof(CanRestart));
    OnPropertyChanged(nameof(CanLogs));
    OnPropertyChanged(nameof(CanExec));
    OnPropertyChanged(nameof(CanPortForward));
    OnPropertyChanged(nameof(CanStopPortForward));
    OnPropertyChanged(nameof(CanCordon));
    OnPropertyChanged(nameof(CanUncordon));
    OnPropertyChanged(nameof(CanDrain));
    OnPropertyChanged(nameof(CanTrigger));
    OnPropertyChanged(nameof(CanResize));
    OnPropertyChanged(nameof(CanRetain));
    OnPropertyChanged(nameof(CanRollout));
    OnPropertyChanged(nameof(CanApprove));
    OnPropertyChanged(nameof(CanToken));
    OnPropertyChanged(nameof(CanAttach));
    OnPropertyChanged(nameof(CanAttachVolume));
    OnPropertyChanged(nameof(CanDetachVolume));
    OnPropertyChanged(nameof(CanReleaseVolumeForCsi));
    OnPropertyChanged(nameof(CanScheduleBackup));
    OnPropertyChanged(nameof(CanCreateBackupJob));
    OnPropertyChanged(nameof(CanEditBackupJob));
    OnPropertyChanged(nameof(CanRunBackupJob));
    OnPropertyChanged(nameof(CanDebug));
    OnPropertyChanged(nameof(CanApply));
    OnPropertyChanged(nameof(CanCreateResource));
    OnPropertyChanged(nameof(CanReloadYaml));
    OnPropertyChanged(nameof(CanApplyYaml));
    OnPropertyChanged(nameof(CanEditData));
    SyncFooter();
    OnPropertyChanged(nameof(CanBrowseFiles));
    BrowseFilesCommand.NotifyCanExecuteChanged();
  }

  private void NotifyDetailsUi() {
    OnPropertyChanged(nameof(ShowEventsTab));
    OnPropertyChanged(nameof(ShowImagesTab));
    OnPropertyChanged(nameof(ShowPodsTab));
    OnPropertyChanged(nameof(ShowLogsTab));
    OnPropertyChanged(nameof(ShowTerminalTab));
    OnPropertyChanged(nameof(ShowHelmHistoryTab));
    OnPropertyChanged(nameof(ShowHelmValuesTab));
    OnPropertyChanged(nameof(ShowHelmManifestTab));
    OnPropertyChanged(nameof(ShowPodPicker));
    OnPropertyChanged(nameof(ShowContainerPicker));
    OnPropertyChanged(nameof(HasContainers));
    OnPropertyChanged(nameof(HasSelectedRow));
    OnPropertyChanged(nameof(DetailsTitle));
    OnPropertyChanged(nameof(CanLogs));
    OnPropertyChanged(nameof(CanExec));
    OnPropertyChanged(nameof(CanPortForward));
    OnPropertyChanged(nameof(CanStopPortForward));
    OnPropertyChanged(nameof(CanCreateResource));
    OnPropertyChanged(nameof(CanReloadYaml));
    OnPropertyChanged(nameof(CanApplyYaml));
    OnPropertyChanged(nameof(CanEditData));
    SyncFooter();
    OnPropertyChanged(nameof(CanBrowseFiles));
    BrowseFilesCommand.NotifyCanExecuteChanged();
  }

  private DispatcherTimer CreateRefreshTimer() {
    var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
    timer.Tick += OnRefreshTimerTick;

    return timer;
  }

  private void OnRefreshTimerTick(object? sender, EventArgs e) =>
    _ = RefreshFromTimerAsync();

  private async Task RefreshFromTimerAsync() {
    if (_timerBusy || _refreshBusy)
      return;

    _timerBusy = true;

    try {
      if (SelectedDescriptor?.Id == ResourceCatalog.LonghornBackupJobsId)
        await StampRecurringRunsAsync();

      // Keep sparklines warm with a light metrics poll (nodes + metrics-server only).
      if (UsageSampleDue()) {
        await Overview.SampleAsync(includeWorkloads: false);
        _lastUsageSample = DateTimeOffset.UtcNow;
      }

      // Watch already keeps the table live; skip cluster-wide pod/RS + issue scans.
      if (_watchHealthy && IsWatchable(SelectedDescriptor))
        return;

      // Overview / Workloads / other non-watch views: full list scans — throttle on low-RAM hosts.
      if (!IsWatchable(SelectedDescriptor) && !HeavyRefreshDue())
        return;

      await RefreshRowsAsync();
    }
    catch (Exception ex) when (ex is not OperationCanceledException) {
      _setStatus(ex.Message);
    }
    finally {
      _timerBusy = false;
    }
  }

  private bool HeavyRefreshDue() =>
    DateTimeOffset.UtcNow - _lastHeavyRefresh >= HeavyRefreshInterval;

  private bool UsageSampleDue() =>
    DateTimeOffset.UtcNow - _lastUsageSample >= UsageSampleInterval;

  private void StartWatch(ResourceDescriptor? descriptor, string? resourceVersion) {
    StopWatch();

    if (!IsWatchable(descriptor) || _workspace.Session is null || descriptor is null)
      return;

    var generation = ++_watchGeneration;
    var cts = new CancellationTokenSource();
    _watchCts = cts;
    _watchHealthy = true;
    var selector = string.IsNullOrWhiteSpace(LabelSelector) ? null : LabelSelector.Trim();
    var session = _workspace.Session;
    _ = WatchLoopAsync(session, descriptor, resourceVersion, selector, generation, cts.Token);
  }

  private void StopWatch() {
    _watchHealthy = false;
    _watchCts?.Cancel();
    _watchCts?.Dispose();
    _watchCts = null;
  }

  private static bool IsWatchable(ResourceDescriptor? descriptor) =>
    descriptor is not null
    && descriptor.Id is not ResourceCatalog.ApplicationsId
      and not ResourceCatalog.PortForwardingId
      and not ResourceCatalog.HelmChartsId
      and not ResourceCatalog.HelmReleasesId
      and not ResourceCatalog.DaprSidecarsId
      and not ResourceCatalog.DaprControlPlaneId
      and not ResourceCatalog.OverviewId
      and not ResourceCatalog.WorkloadsOverviewId;

  private async Task WatchLoopAsync(
    IClusterSession session,
    ResourceDescriptor descriptor,
    string? resourceVersion,
    string? selector,
    int generation,
    CancellationToken cancellationToken) {

    try {
      await foreach (var ev in session.WatchAsync(
        descriptor.ToRef(),
        Configuration.AllNamespaces,
        resourceVersion,
        selector,
        cancellationToken).ConfigureAwait(false)) {

        if (generation != _watchGeneration)
          return;

        if (ev.Type is "Error")
          break;

        await Dispatcher.UIThread.InvokeAsync(() => ApplyWatchEvent(descriptor, ev, generation));
      }
    }
    catch (OperationCanceledException) {
      return;
    }
    catch (Exception) {
    }

    await Dispatcher.UIThread.InvokeAsync(() => {
      if (generation == _watchGeneration)
        _watchHealthy = false;
    });
  }

  private void ApplyWatchEvent(ResourceDescriptor descriptor, ClusterWatchEvent ev, int generation) {
    if (generation != _watchGeneration || SelectedDescriptor?.Id != descriptor.Id || ev.Object is null)
      return;

    if (ev.Type is not ("Added" or "Modified" or "Deleted"))
      return;

    var previous = _listedRows.FirstOrDefault(item => item.Uid == JsonPath.Uid(ev.Object));
    var attachment = previous?.RelatedLonghornAttachment;
    var row = ResourceRow.From(ev.Object, descriptor, longhornAttachment: attachment);
    var index = previous is null ? -1 : _listedRows.IndexOf(previous);

    if (ev.Type == "Deleted" || !ClusterWorkspace.Matches(row, Filter)) {
      if (index >= 0)
        _listedRows.RemoveAt(index);
    }
    else if (index < 0) {
      ApplyRecurringRun(row);
      _listedRows.Add(row);
    }
    else {
      _listedRows[index].CopyFrom(row);
      ApplyRecurringRun(_listedRows[index]);
    }

    ApplyColumnFilters();
  }
}
