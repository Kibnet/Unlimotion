using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using DynamicData;
using DynamicData.Binding;
using PropertyChanged;
using ReactiveUI;
using Unlimotion.Domain;
using Unlimotion.TaskTree;
using DomainTaskStatus = Unlimotion.Domain.TaskStatus;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion.ViewModel
{
    public sealed record ParentEmoji(string ParentId, string Title, string Emoji);

    [AddINotifyPropertyChangedInterface]
    public class TaskItemViewModel : DisposableList
    {
        public string SourceId { get; }
        public INotificationManagerWrapper? NotificationManager { get; set; }
        public MainWindowViewModel? MainWindow { get; set; }
        public Func<bool>? IsInitializedProvider { get; set; }

        public TaskItemViewModel(
            TaskItem model,
            ITaskStorage taskStorage,
            Func<bool>? isInitializedProvider = null,
            TaskItemViewModelContext? context = null)
        {
            IsInitializedProvider = isInitializedProvider ?? (() => true);
            SourceId = context?.SourceId ?? TaskSourceDescriptor.DefaultSourceId;
            NotificationManager = context?.NotificationManager;
            MainWindow = context?.MainWindow;
            _taskStorage = taskStorage;
            _containsTasks = new ReadOnlyObservableCollection<TaskItemViewModel>(_containsTasksSource);
            _parentsTasks = new ReadOnlyObservableCollection<TaskItemViewModel>(_parentsTasksSource);
            _blocksTasks = new ReadOnlyObservableCollection<TaskItemViewModel>(_blocksTasksSource);
            _blockedByTasks = new ReadOnlyObservableCollection<TaskItemViewModel>(_blockedByTasksSource);
            if (ProbeCompactStartupObservers)
                ApplyModel(model);
            else
                Model = model;
            Init(taskStorage);
        }

        private ITaskStorage _taskStorage = null!;

        private ReactiveCommand<Unit, Unit>? saveItemCommand;
        public ReactiveCommand<Unit, Unit> SaveItemCommand
        {
            get => GetOrCreateCommand(ref saveItemCommand, CreateSaveItemCommand);
            set { lock (commandInitializationLock) saveItemCommand = value; }
        }

        private readonly ObservableCollectionExtended<TaskItemViewModel> _containsTasksSource = new();
        private readonly ObservableCollectionExtended<TaskItemViewModel> _parentsTasksSource = new();
        private IReadOnlyList<RepeaterPatternViewModel>? _repeaters;
        private object? _repeaterTemplatesLock;
        private readonly ObservableCollectionExtended<TaskItemViewModel> _blocksTasksSource = new();
        private readonly ObservableCollectionExtended<TaskItemViewModel> _blockedByTasksSource = new();
        private readonly ReadOnlyObservableCollection<TaskItemViewModel> _containsTasks;
        private readonly ReadOnlyObservableCollection<TaskItemViewModel> _parentsTasks;
        private readonly ReadOnlyObservableCollection<TaskItemViewModel> _blocksTasks;
        private readonly ReadOnlyObservableCollection<TaskItemViewModel> _blockedByTasks;
        private readonly SerialDisposable _repeaterPropertyChangedSubscription = new();
        private readonly SerialDisposable _completionCriteriaPropertyChangedSubscription = new();
        private readonly object _pendingSavesLock = new();
        private readonly HashSet<Task> _pendingSaves = [];
        private readonly HashSet<Task> _pendingWriteProducers = [];
        private readonly CancellationTokenSource _writeProducerLifetime = new();
        private readonly object _editorStateLock = new();
        private bool _acceptingSaves = true;
        private long _appliedStorageRevision;
        private long _editableRevision;
        private long _persistedEditableRevision;
        private TaskItem? _latestEditorSnapshot;
        private readonly Dictionary<PendingTaskField, long> _latestEditableRevisionByField = [];
        private readonly Dictionary<PendingTaskField, long> _persistedEditableRevisionByField = [];
        private int _statusOperationCount;
        private bool _isReloading;
        private bool _isMissingFromStorage;
        private bool _isDisposed;
        private bool _deferredAutosave;
        private bool _requiresStatusReadBack;
        public bool IsTaskOperationBusy => Volatile.Read(ref _statusOperationCount) > 0 || _isReloading;
        public bool CanChangeTaskStatus => MainWindow?.Settings.IsSourceMutationBlocked != true && !IsTaskOperationBusy && !_isMissingFromStorage &&
            !_requiresStatusReadBack && _acceptingSaves;
        public bool CanReloadTask => !IsTaskOperationBusy && !_isMissingFromStorage && _acceptingSaves;
        public bool IsMissingFromStorage => _isMissingFromStorage;
        public string TaskOperationError { get; private set; } = string.Empty;
        public string TaskOperationDetails { get; private set; } = string.Empty;
        public bool HasTaskOperationError => !string.IsNullOrEmpty(TaskOperationError);
        public bool HasTaskOperationDetails => !string.IsNullOrEmpty(TaskOperationDetails);
        private ReactiveCommand<Unit, Unit>? reloadTaskCommand;
        public ReactiveCommand<Unit, Unit> ReloadTaskCommand =>
            GetOrCreateCommand(ref reloadTaskCommand, CreateReloadTaskCommand);
        private Task? _sealedPendingSavesTask;
        private bool _isUpdatingFromModel;
        public bool IsHighlighted { get; set; }
        private TimeSpan? plannedPeriod;
        private DateCommands? commands;
        private SetDurationCommands? setDurationCommands;
        private readonly object commandInitializationLock = new();
        private readonly CompositeDisposable deferredCommandLifetime = new();
        // Only the open task card needs the duration menu and its reactive subscriptions.
        public SetDurationCommands SetDurationCommands
        {
            get => GetOrCreateCommand(ref setDurationCommands, () => new SetDurationCommands(this));
            set { lock (commandInitializationLock) setDurationCommands = value; }
        }
        internal static bool ProbeCompactStartupObservers { get; set; }
        internal static bool ProbeLazyPersistenceCommands { get; set; }
        internal static bool ProbeMemoizeTitleEmoji { get; set; }

        public static TimeSpan DefaultThrottleTime = TimeSpan.FromSeconds(10);
        public static TimeSpan InProgressElapsedRefreshInterval { get; set; } = TimeSpan.FromMinutes(1);
        public static IScheduler? InProgressElapsedRefreshScheduler { get; set; }
        public TimeSpan PropertyChangedThrottleTimeSpanDefault { get; set; } = DefaultThrottleTime;
        private bool IsInitialized => IsInitializedProvider?.Invoke() ?? true;
        private bool CanTrackEditableChange => IsInitialized && !_isUpdatingFromModel;

        private bool CanAutosave =>
            CanTrackEditableChange &&
            !_isReloading && !_isMissingFromStorage && _acceptingSaves &&
            !_requiresStatusReadBack &&
            Volatile.Read(ref _statusOperationCount) == 0;

        private bool AdmitAutosave()
        {
            lock (_pendingSavesLock)
            {
                if ((_isReloading || _requiresStatusReadBack) && CanTrackEditableChange &&
                    _acceptingSaves && !_isMissingFromStorage)
                    _deferredAutosave = true;
                return CanAutosave;
            }
        }

        private IObservable<T> ObserveProperty<T>(string propertyName, Func<TaskItemViewModel, T> valueProvider) =>
            Observable.Create<T>(observer =>
            {
                var gate = new object();
                var disposed = false;
                PropertyChangedEventHandler? handler = null;
                handler = (_, args) =>
                {
                    if (!string.IsNullOrEmpty(args.PropertyName) &&
                        !string.Equals(args.PropertyName, propertyName, StringComparison.Ordinal))
                    {
                        return;
                    }

                    lock (gate)
                    {
                        if (!disposed) observer.OnNext(valueProvider(this));
                    }
                };

                var inpc = (INotifyPropertyChanged)this;
                lock (gate)
                {
                    inpc.PropertyChanged += handler;
                    try
                    {
                        observer.OnNext(valueProvider(this));
                    }
                    catch
                    {
                        disposed = true;
                        inpc.PropertyChanged -= handler;
                        throw;
                    }
                }

                return Disposable.Create(() =>
                {
                    lock (gate)
                    {
                        if (disposed) return;
                        disposed = true;
                        inpc.PropertyChanged -= handler;
                    }
                });
            })
            .DistinctUntilChanged();

        internal bool HasPendingEditableChanges
        {
            get
            {
                lock (_editorStateLock)
                {
                    return GetPendingEditableFieldsNoLock() != PendingTaskField.None;
                }
            }
        }

        private void Init(ITaskStorage taskStorage)
        {
            Disposable.Create(() =>
            {
                lock (_pendingSavesLock)
                {
                    _acceptingSaves = false;
                    _isDisposed = true;
                }
                _writeProducerLifetime.Cancel();
            }).AddToDispose(this);
            _repeaterPropertyChangedSubscription.AddToDispose(this);
            _completionCriteriaPropertyChangedSubscription.AddToDispose(this);
            _writeProducerLifetime.AddToDispose(this);
            deferredCommandLifetime.AddToDispose(this);
            if (!ProbeLazyPersistenceCommands) _ = SaveItemCommand;
            ObserveProperty(nameof(MainWindow), static task => task.MainWindow)
                .Select(owner => owner is null ? Observable.Return(false) :
                    owner.Settings.WhenAnyValue(settings => settings.IsSourceMutationBlocked))
                .Switch()
                .Subscribe(blocked =>
                {
                    NotifyTaskOperationState();
                    if (blocked) return;
                    lock (_pendingSavesLock)
                    {
                        if (!_deferredAutosave || !CanAutosave || _isDisposed ||
                            MainWindow?.taskRepository?.Tasks.Items.Contains(this) != true) return;
                        _deferredAutosave = false;
                        ExecuteSaveCommand();
                    }
                }).AddToDispose(this);
            if (!ProbeLazyPersistenceCommands) _ = ReloadTaskCommand;

            NotifyCollectionChangedEventHandler completionCriteriaChangedHandler = (_, __) => OnCompletionCriteriaChanged();
            CompletionCriteria.CollectionChanged += completionCriteriaChangedHandler;
            Disposable.Create(() => CompletionCriteria.CollectionChanged -= completionCriteriaChangedHandler).AddToDispose(this);
            RegisterCompletionCriteriaPropertyChangedSubscription();

            if (ProbeCompactStartupObservers)
                InitCompactDisplayObservers();
            else
                InitDisplayObservers();

            RemoveFunc = async parent =>
            {
                if (parent != null && Parents.Count > 1)
                    return await taskStorage.Delete(this, parent);
                return await taskStorage.Delete(this);
            };

            CloneFunc = async destination =>
            {
                var clone = await taskStorage.Clone(this, destination);
                return clone;
            };


            //Subscribe to Save when property changed
            if (this is INotifyPropertyChanged inpc)
            {
                var propertyChanged = Observable
                    .FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                        h => inpc.PropertyChanged += h,
                        h => inpc.PropertyChanged -= h)
                    .Select(changed => GetPendingTaskField(changed.EventArgs.PropertyName))
                    .Where(field => field != PendingTaskField.None)
                    .Where(_ => CanTrackEditableChange)
                    .Do(MarkEditableChanged)
                    .Throttle(PropertyChangedThrottleTimeSpanDefault)
                    .Where(_ => AdmitAutosave());

                propertyChanged
                    .Subscribe(_ => ExecuteSaveCommand())
                    .AddToDispose(this);
            }

            // Loading an authoritative model (including legacy data) must not clear its repeater.
            ObserveProperty(nameof(PlannedBeginDateTime), static task => task.PlannedBeginDateTime)
                .Skip(1)
                .Where(begin => !begin.HasValue && !_isUpdatingFromModel)
                .Subscribe(_ => Repeater = null)
                .AddToDispose(this);

            //При изменении начала
            ObserveProperty(nameof(PlannedBeginDateTime), static task => task.PlannedBeginDateTime)
                .Subscribe(b =>
                {
                    if (b.HasValue)
                    {
                        if (PlannedEndDateTime != null)
                        {
                            if (plannedPeriod.HasValue)
                            {
                                var newValue = b.Value.Add(plannedPeriod.Value);
                                if (PlannedEndDateTime != newValue) PlannedEndDateTime = newValue;
                            }
                            else
                            {
                                plannedPeriod = b.Value <= PlannedEndDateTime
                                    ? PlannedEndDateTime - b.Value
                                    : null;
                            }
                        }
                        else
                        {
                            PlannedEndDateTime = b.Value;
                        }
                    }
                })
                .AddToDispose(this);

            ObserveProperty(nameof(PlannedEndDateTime), static task => task.PlannedEndDateTime)
                .Subscribe(b =>
                {
                    if (PlannedBeginDateTime != null && b.HasValue)
                    {
                        plannedPeriod = PlannedBeginDateTime <= b.Value
                            ? b.Value - PlannedBeginDateTime
                            : null;
                    }
                })
                .AddToDispose(this);

            ObserveProperty(nameof(Repeater), static task => task.Repeater)
                .Subscribe(RegisterRepeaterPropertyChangedSubscription)
                .AddToDispose(this);

        }

        private void InitDisplayObservers()
        {
            // Пересчитываем emoji текущей задачи и всех потомков при локальном изменении заголовка.
            ObserveProperty(nameof(Title), static task => task.Title)
                .Subscribe(_ =>
                {
                    RecalculateEmoji();
                    RefreshDescendantEmojiFields();
                })
                .AddToDispose(this);

            ObserveProperty(nameof(Status), static task => task.Status)
                .Subscribe(_ => RefreshStatusOptions())
                .AddToDispose(this);

            ObserveProperty(nameof(Status), static task => task.Status)
                .Skip(1)
                .Where(_ => CanAutosave)
                .Subscribe(_ => ExecuteSaveCommand())
                .AddToDispose(this);

            ObserveProperty(nameof(Status), static task => task.Status)
                .Select(status => status == DomainTaskStatus.InProgress
                    ? Observable
                        .Timer(
                            TimeSpan.Zero,
                            InProgressElapsedRefreshInterval,
                            InProgressElapsedRefreshScheduler ?? RxSchedulers.MainThreadScheduler)
                        .Select(_ => Unit.Default)
                    : Observable.Empty<Unit>())
                .Switch()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(_ => OnPropertyChanged(nameof(InProgressElapsed)))
                .AddToDispose(this);

            Observable.CombineLatest(
                    ObserveProperty(nameof(Status), static task => task.Status),
                    ObserveProperty(nameof(StartedDateTime), static task => task.StartedDateTime),
                    static (status, startedDateTime) => (status, startedDateTime))
                .Where(values => values.Item1 == DomainTaskStatus.InProgress)
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(_ => OnPropertyChanged(nameof(InProgressElapsed)))
                .AddToDispose(this);

            Observable.Merge(
                    ObserveProperty(nameof(IsCanBeCompleted), static task => task.IsCanBeCompleted).Select(_ => Unit.Default),
                    ObserveProperty(nameof(PlannedBeginDateTime), static task => task.PlannedBeginDateTime).Select(_ => Unit.Default))
                .Subscribe(_ => RefreshStatusOptions())
                .AddToDispose(this);
        }

        private void InitCompactDisplayObservers()
        {
            var source = (INotifyPropertyChanged)this;
            var title = Title;
            var status = Status;
            var canComplete = IsCanBeCompleted;
            var plannedBegin = PlannedBeginDateTime;
            var started = StartedDateTime;
            var clock = new SerialDisposable();
            var changes = new CompositeDisposable(clock);
            var mainScheduler = RxSchedulers.MainThreadScheduler;
            var gate = new object();
            var disposed = false;

            source.PropertyChanged += OnDisplayPropertyChanged;
            Disposable.Create(() =>
            {
                lock (gate) disposed = true;
                source.PropertyChanged -= OnDisplayPropertyChanged;
                changes.Dispose();
            }).AddToDispose(this);

            RefreshTitle();
            RefreshStatusOptions();
            ConfigureClock();
            if (status == DomainTaskStatus.InProgress) ScheduleElapsedRefresh();

            void RefreshTitle()
            {
                RecalculateEmoji();
                RefreshDescendantEmojiFields();
            }

            void OnDisplayPropertyChanged(object? _, PropertyChangedEventArgs args)
            {
                var property = args.PropertyName;
                if (property is not (null or "" or nameof(Title) or nameof(Status) or nameof(StartedDateTime)
                    or nameof(IsCanBeCompleted) or nameof(PlannedBeginDateTime))) return;

                lock (gate)
                {
                    if (disposed) return;
                    var all = string.IsNullOrEmpty(property);
                    if ((all || property == nameof(Title)) && !string.Equals(title, Title, StringComparison.Ordinal))
                    {
                        title = Title;
                        RefreshTitle();
                    }

                    var statusChanged = (all || property == nameof(Status)) && status != Status;
                    if (statusChanged)
                    {
                        status = Status;
                        RefreshStatusOptions();
                        if (CanAutosave) ExecuteSaveCommand();
                        ConfigureClock();
                        if (status == DomainTaskStatus.InProgress) ScheduleElapsedRefresh();
                    }

                    if ((all || property == nameof(StartedDateTime)) && started != StartedDateTime)
                    {
                        started = StartedDateTime;
                        if (status == DomainTaskStatus.InProgress) ScheduleElapsedRefresh();
                    }

                    if ((all || property == nameof(IsCanBeCompleted)) && canComplete != IsCanBeCompleted)
                    {
                        canComplete = IsCanBeCompleted;
                        RefreshStatusOptions();
                    }

                    if ((all || property == nameof(PlannedBeginDateTime)) && plannedBegin != PlannedBeginDateTime)
                    {
                        plannedBegin = PlannedBeginDateTime;
                        RefreshStatusOptions();
                    }
                }
            }

            void ConfigureClock()
            {
                clock.Disposable = status == DomainTaskStatus.InProgress
                    ? Observable.Timer(TimeSpan.Zero, InProgressElapsedRefreshInterval,
                            InProgressElapsedRefreshScheduler ?? mainScheduler)
                        .ObserveOn(mainScheduler)
                        .Subscribe(_ => OnPropertyChanged(nameof(InProgressElapsed)))
                    : null;
            }

            void ScheduleElapsedRefresh()
            {
                var scheduled = new SingleAssignmentDisposable();
                changes.Add(scheduled);
                scheduled.Disposable = mainScheduler.Schedule(() =>
                {
                    try { OnPropertyChanged(nameof(InProgressElapsed)); }
                    finally { changes.Remove(scheduled); }
                });
            }
        }

        private ReactiveCommand<Unit, Unit> CreateSaveItemCommand()
        {
            var command = ReactiveCommand.CreateFromTask(SaveItemAsync, ObserveSourceAdmission());
            deferredCommandLifetime.Add(command.ThrownExceptions.Subscribe(new ObservableExceptionHandler(NotificationManager)));
            return command;
        }

        private async Task SaveItemAsync()
        {
            if (MainWindow?.Settings.IsSourceMutationBlocked == true) return;
            if (_isMissingFromStorage) return;
            if (_isReloading)
            {
                lock (_pendingSavesLock) _deferredAutosave = true;
                return;
            }
            if (_requiresStatusReadBack)
                throw new InvalidOperationException(L10n.Get("TaskStatusOutcomeUnknown"));
            var pendingEditor = CapturePendingEditorState();
            var revision = pendingEditor?.Revision ?? GetEditableRevision();
            var snapshot = pendingEditor is { } editor
                ? MergeAuthoritativeStateWithPendingLocalFields(Model, editor.Snapshot, editor.Fields)
                : TaskItemSnapshot.Clone(Model);
            await _taskStorage.Update(snapshot);
            MarkEditableRevisionPersisted(revision, pendingEditor?.Fields ?? PendingTaskField.None);
        }

        private ReactiveCommand<Unit, Unit> CreateReloadTaskCommand()
        {
            var command = ReactiveCommand.CreateFromTask(async () => { await ReloadTaskAsync(); },
                ObserveProperty(nameof(CanReloadTask), static task => task.CanReloadTask));
            deferredCommandLifetime.Add(command.ThrownExceptions.Subscribe(new ObservableExceptionHandler(NotificationManager)));
            return command;
        }

        private void RegisterRepeaterPropertyChangedSubscription(RepeaterPatternViewModel? repeater)
        {
            NotifyRepeaterListMarkerChanged();

            if (repeater is not INotifyPropertyChanged inpc)
            {
                _repeaterPropertyChangedSubscription.Disposable = Disposable.Empty;
                return;
            }

            var repeaterChanges = Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                handler => inpc.PropertyChanged += handler,
                handler => inpc.PropertyChanged -= handler);

            var markerSubscription = repeaterChanges
                .Where(changed => IsRepeaterPatternMarkerProperty(changed.EventArgs.PropertyName))
                .Subscribe(_ => NotifyRepeaterListMarkerChanged());

            var saveSubscription = repeaterChanges
                .Where(changed => IsRepeaterPatternPersistenceProperty(changed.EventArgs.PropertyName))
                .Where(_ => CanTrackEditableChange)
                .Do(_ => MarkEditableChanged(PendingTaskField.Repeater))
                .Throttle(TimeSpan.FromSeconds(2))
                .Where(_ => AdmitAutosave())
                .Subscribe(_ => ExecuteSaveCommand());

            _repeaterPropertyChangedSubscription.Disposable = new CompositeDisposable(markerSubscription, saveSubscription);
        }

        private void NotifyRepeaterListMarkerChanged()
        {
            OnPropertyChanged(nameof(IsHaveRepeater));
            OnPropertyChanged(nameof(RepeaterListMarker));
            OnPropertyChanged(nameof(RepeaterListMarkerToolTip));
            OnPropertyChanged(nameof(SelectedRepeaterTemplate));
        }

        private void OnPropertyChanged(string propertyName)
        {
            if (this is not INotifyPropertyChanged propertyChangedSource)
            {
                return;
            }

            var propertyChangedHandler = propertyChangedSource
                .GetType()
                .GetField(
                    nameof(INotifyPropertyChanged.PropertyChanged),
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                ?.GetValue(propertyChangedSource) as PropertyChangedEventHandler;

            propertyChangedHandler?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private static bool IsRepeaterPatternMarkerProperty(string? propertyName)
        {
            return string.IsNullOrEmpty(propertyName) ||
                   propertyName is nameof(RepeaterPatternViewModel.Type)
                       or nameof(RepeaterPatternViewModel.SelectedRepeaterType)
                       or nameof(RepeaterPatternViewModel.Period)
                       or nameof(RepeaterPatternViewModel.WorkDays)
                       or nameof(RepeaterPatternViewModel.Monday)
                       or nameof(RepeaterPatternViewModel.Tuesday)
                       or nameof(RepeaterPatternViewModel.Wednesday)
                       or nameof(RepeaterPatternViewModel.Thursday)
                       or nameof(RepeaterPatternViewModel.Friday)
                       or nameof(RepeaterPatternViewModel.Saturday)
                       or nameof(RepeaterPatternViewModel.Sunday)
                       or nameof(RepeaterPatternViewModel.AfterComplete)
                       or nameof(RepeaterPatternViewModel.Title);
        }

        private static bool IsRepeaterPatternPersistenceProperty(string? propertyName)
        {
            return string.IsNullOrEmpty(propertyName) ||
                   propertyName is nameof(RepeaterPatternViewModel.AfterComplete)
                       or nameof(RepeaterPatternViewModel.Period)
                       or nameof(RepeaterPatternViewModel.Monday)
                       or nameof(RepeaterPatternViewModel.Tuesday)
                       or nameof(RepeaterPatternViewModel.Wednesday)
                       or nameof(RepeaterPatternViewModel.Thursday)
                       or nameof(RepeaterPatternViewModel.Friday)
                       or nameof(RepeaterPatternViewModel.Saturday)
                       or nameof(RepeaterPatternViewModel.Sunday);
        }

        public void ApplyRelations(
            IReadOnlyList<TaskItemViewModel> containsTasks,
            IReadOnlyList<TaskItemViewModel> parentsTasks,
            IReadOnlyList<TaskItemViewModel> blocksTasks,
            IReadOnlyList<TaskItemViewModel> blockedByTasks,
            bool refreshComputed = true)
        {
            SynchronizeTaskCollection(_containsTasksSource, containsTasks);
            SynchronizeTaskCollection(_parentsTasksSource, parentsTasks);
            SynchronizeTaskCollection(_blocksTasksSource, blocksTasks);
            SynchronizeTaskCollection(_blockedByTasksSource, blockedByTasks);

            if (refreshComputed)
            {
                RefreshComputedFields();
            }

            RefreshStatusOptions();
        }

        public void RefreshComputedFields()
        {
            RecalculateEmoji();
        }

        private void RecalculateEmoji()
        {
            if (ParentsTasks.Count == 0)
            {
                if (ParentEmojis.Count != 0) ParentEmojis = [];
                ParentEmojiTrail = string.Empty;
                GetAllEmoji = Emoji;
                return;
            }

            var entries = GetAllParents()
                .Select(p => new ParentEmoji(p.Id, p.Title ?? string.Empty, p.Emoji))
                .Where(entry => !string.IsNullOrEmpty(entry.Emoji))
                .ToArray();
            if (!ParentEmojis.SequenceEqual(entries))
                ParentEmojis = entries;
            ParentEmojiTrail = string.Concat(entries.Select(entry => entry.Emoji));
            GetAllEmoji = ParentEmojiTrail;
        }

        private void RefreshDescendantEmojiFields()
        {
            foreach (var descendant in GetChildrenTasks(static _ => true))
            {
                descendant.RefreshComputedFields();
            }
        }

        private static void SynchronizeTaskCollection(
            ObservableCollectionExtended<TaskItemViewModel> source,
            IReadOnlyList<TaskItemViewModel>? target)
        {
            if (target == null || target.Count == 0)
            {
                if (source.Count > 0)
                {
                    source.Clear();
                }
                return;
            }

            var orderedDistinct = target
                .Where(item => item != null && !string.IsNullOrEmpty(item.Id))
                .GroupBy(item => item.Id)
                .Select(group => group.First())
                .ToList();

            var targetIds = new HashSet<string>(orderedDistinct.Select(item => item.Id));
            for (var i = source.Count - 1; i >= 0; i--)
            {
                if (!targetIds.Contains(source[i].Id))
                {
                    source.RemoveAt(i);
                }
            }

            for (var i = 0; i < orderedDistinct.Count; i++)
            {
                var desired = orderedDistinct[i];
                if (i < source.Count && source[i].Id == desired.Id)
                {
                    continue;
                }

                var existingIndex = -1;
                for (var j = 0; j < source.Count; j++)
                {
                    if (source[j].Id == desired.Id)
                    {
                        existingIndex = j;
                        break;
                    }
                }

                if (existingIndex >= 0)
                {
                    source.Move(existingIndex, i);
                }
                else
                {
                    source.Insert(i, desired);
                }
            }

            while (source.Count > orderedDistinct.Count)
            {
                source.RemoveAt(source.Count - 1);
            }
        }

        private IEnumerable<TaskItemViewModel> GetChildrenTasks(Func<TaskItemViewModel, bool> predicate)
        {
            var queue = new Queue<TaskItemViewModel>();
            var visited = new HashSet<string>();

            foreach (var child in ContainsTasks)
            {
                queue.Enqueue(child);
            }

            while (queue.TryDequeue(out var current))
            {
                if (!visited.Add(current.Id))
                {
                    continue;
                }

                if (predicate(current))
                {
                    yield return current;
                }

                foreach (var child in current.ContainsTasks)
                {
                    queue.Enqueue(child);
                }
            }
        }

        private ICommand? archiveCommand;
        private ICommand? addCompletionCriterionCommand;
        private ICommand? removeCompletionCriterionCommand;

        private T GetOrCreateCommand<T>(ref T? command, Func<T> create) where T : class
        {
            lock (commandInitializationLock)
            {
                if (command is not null) return command;
                command = create();
                // CompositeDisposable safely disposes commands first accessed after VM teardown.
                if (command is IDisposable disposable) deferredCommandLifetime.Add(disposable);
                return command;
            }
        }

        private IObservable<bool> ObserveSourceAdmission() =>
            ObserveProperty(nameof(MainWindow), static task => task.MainWindow)
                .Select(owner => owner is null ? Observable.Return(true) :
                    owner.Settings.WhenAnyValue(settings => settings.IsSourceMutationBlocked).Select(blocked => !blocked))
                .Switch();

        public ICommand ArchiveCommand
        {
            get => GetOrCreateCommand(ref archiveCommand, () => ReactiveCommand.CreateFromTask(
                ExecuteTrackedArchiveCommandAsync,
                ObserveProperty(nameof(Status), static task => task.Status)
                    .Select(status => status != DomainTaskStatus.Completed)
                    .CombineLatest(ObserveProperty(nameof(CanChangeTaskStatus), static task => task.CanChangeTaskStatus),
                        static (statusAllowsArchive, canChangeStatus) => statusAllowsArchive && canChangeStatus)));
            set { lock (commandInitializationLock) archiveCommand = value; }
        }

        public ICommand AddCompletionCriterionCommand
        {
            get => GetOrCreateCommand(ref addCompletionCriterionCommand, () => ReactiveCommand.Create(() =>
            {
                if (MainWindow?.Settings.IsSourceMutationBlocked == true) return;
                var criterion = new TaskCompletionCriterion();
                CompletionCriteria.Add(criterion);
                RequestCompletionCriterionFocus(criterion);
            }, ObserveProperty(nameof(Status), static task => task.Status)
                .Select(status => status != DomainTaskStatus.Completed)
                .CombineLatest(ObserveSourceAdmission(), (canEdit, admitted) => canEdit && admitted),
                RxSchedulers.MainThreadScheduler));
            set { lock (commandInitializationLock) addCompletionCriterionCommand = value; }
        }

        public ICommand RemoveCompletionCriterionCommand
        {
            get => GetOrCreateCommand(ref removeCompletionCriterionCommand, () => ReactiveCommand.Create<TaskCompletionCriterion>(criterion =>
            {
                if (MainWindow?.Settings.IsSourceMutationBlocked != true && criterion != null) CompletionCriteria.Remove(criterion);
            }, ObserveProperty(nameof(Status), static task => task.Status)
                .Select(status => status != DomainTaskStatus.Completed)
                .CombineLatest(ObserveSourceAdmission(), (canEdit, admitted) => canEdit && admitted),
                RxSchedulers.MainThreadScheduler));
            set { lock (commandInitializationLock) removeCompletionCriterionCommand = value; }
        }
        public Func<TaskItemViewModel?, Task<bool>> RemoveFunc { get; set; } = null!;
        public Func<TaskItemViewModel, Task<TaskItemViewModel>> CloneFunc { get; set; } = null!;

        public bool RemoveRequiresConfirmation(string? parentId) => parentId == null || (Parents.Contains(parentId) ? Parents.Count == 1 : Parents.Count == 0);

        public TaskItem Model
        {
            get
            {
                return new TaskItem
                {
                    Id = Id,
                    Title = Title,
                    Description = Description,
                    CreatedDateTime = CreatedDateTime,
                    UpdatedDateTime = UpdatedDateTime,
                    UnlockedDateTime = UnlockedDateTime,
                    Status = Status,
                    StatusHistory = StatusHistory.ToList(),
                    CompletionCriteria = CompletionCriteria.ToList(),
                    PlannedBeginDateTime = PlannedBeginDateTime,
                    PlannedEndDateTime = PlannedEndDateTime,
                    PlannedDuration = PlannedDuration,
                    Importance = Importance,
                    Wanted = Wanted,
                    IsCanBeCompleted = IsCanBeCompleted,
                    Version = Version,
                    BlocksTasks = Blocks.ToList(),
                    BlockedByTasks = BlockedBy.ToList(),
                    ContainsTasks = Contains.ToList(),
                    ParentTasks = Parents.ToList(),
                    Repeater = Repeater?.Model!,
                };
            }
            set => ApplyModel(value);
        }

        private void ApplyModel(TaskItem model)
        {
            Id = model.Id;
            Update(model);
        }

        public string Id { get; set; } = "";
        [AlsoNotifyFor(nameof(TitleWithoutEmoji), nameof(Emoji), nameof(OnlyTextTitle))]
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        [AlsoNotifyFor(nameof(AvailabilityOpacity))]
        public bool IsCanBeCompleted { get; set; }
        public double AvailabilityOpacity => IsCanBeCompleted ? 1d : 0.4;
        [AlsoNotifyFor(
            nameof(IsCompleted),
            nameof(StatusOption),
            nameof(StatusTitle),
            nameof(StatusToolTip),
            nameof(ArchiveCommandTitle),
            nameof(CanEditCompletionCriteria),
            nameof(CompletedDateTime),
            nameof(ArchiveDateTime),
            nameof(StartedDateTime),
            nameof(StartedLocalDateTime),
            nameof(InProgressElapsed))]
        public DomainTaskStatus Status { get; set; }
        public ObservableCollection<TaskStatusHistoryEntry> StatusHistory { get; set; } = new();
        public ObservableCollection<TaskCompletionCriterion> CompletionCriteria { get; set; } = new();
        public long CompletionCriterionFocusRequestVersion { get; private set; }
        public string? CompletionCriterionFocusTargetId { get; private set; }
        private ObservableCollection<TaskStatusOption>? _statusOptions;

        public ObservableCollection<TaskStatusOption> StatusOptions
        {
            get
            {
                lock (commandInitializationLock)
                {
                    if (_statusOptions != null) return _statusOptions;

                    var options = new ObservableCollection<TaskStatusOption>(
                        Enum.GetValues<DomainTaskStatus>().Select(TaskStatusOption.CreateTransitionOption));
                    UpdateStatusOptions(options);
                    _statusOptions = options;
                    return options;
                }
            }
        }
        public IEnumerable<TaskStatusOption> AvailableStatusTransitionOptions =>
            StatusOptions.Where(option => option.Status != Status);
        public TaskStatusOption StatusOption
        {
            get => StatusOptions.First(option => option.Status == Status);
            set
            {
                if (value is null || value.Status == Status)
                {
                    return;
                }

                _ = TrySelectStatusOptionAsync(value.Status);
            }
        }
        public string StatusTitle => TaskStatusOption.Find(Status).Title;
        public string StatusToolTip => StatusTitle;
        public string ArchiveCommandTitle => L10n.Get(
            Status == DomainTaskStatus.Archived ? "Unarchive" : "Archive");
        public bool CanEditCompletionCriteria => Status != DomainTaskStatus.Completed;
        public bool? IsCompleted
        {
            get => Status switch
            {
                DomainTaskStatus.Completed => true,
                DomainTaskStatus.Archived => null,
                _ => false
            };
            set => Status = value switch
            {
                true => DomainTaskStatus.Completed,
                null => DomainTaskStatus.Archived,
                _ => DomainTaskStatus.NotReady
            };
        }
        public int Version { get; set; }
        public DateTimeOffset CreatedDateTime { get; set; }
        public DateTimeOffset? UpdatedDateTime { get; set; }
        public DateTimeOffset? UnlockedDateTime { get; set; }
        public DateTimeOffset? CompletedDateTime { get; set; }
        public DateTimeOffset? ArchiveDateTime { get; set; }
        [AlsoNotifyFor(nameof(StartedLocalDateTime))]
        public DateTimeOffset? StartedDateTime { get; set; }
        public DateTime? StartedLocalDateTime => StartedDateTime?.LocalDateTime;
        public string InProgressElapsed => StartedDateTime is null
            ? string.Empty
            : FormatInProgressElapsed(DateTimeOffset.Now - StartedDateTime.Value.ToLocalTime());
        public DateTime? PlannedBeginDateTime { get; set; }
        public DateTime? PlannedEndDateTime { get; set; }

        private static string FormatInProgressElapsed(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            var totalHours = (int)Math.Floor(elapsed.TotalHours);
            return $"{totalHours:00}:{elapsed.Minutes:00}";
        }

        /// <summary>
        /// Период планируемых дат, вычислимое поле
        /// </summary>
        public TimeSpan? PlannedPeriod
        {
            get => plannedPeriod;
            set => plannedPeriod = value;
        }

        public TimeSpan? PlannedDuration { get; set; }
        public int Importance { get; set; }
        [AlsoNotifyFor(nameof(WantedFromUi))]
        public bool Wanted { get; set; }

        public bool WantedFromUi
        {
            get => Wanted;
            set => SetWantedFromUi(value);
        }

        public ReadOnlyObservableCollection<TaskItemViewModel> ContainsTasks => _containsTasks;

        public ReadOnlyObservableCollection<TaskItemViewModel> ParentsTasks => _parentsTasks;

        public ReadOnlyObservableCollection<TaskItemViewModel> BlocksTasks => _blocksTasks;

        public ReadOnlyObservableCollection<TaskItemViewModel> BlockedByTasks => _blockedByTasks;

        public ObservableCollection<string> Contains { get; set; } = new();
        public ObservableCollection<string> Parents { get; set; } = new();
        public ObservableCollection<string> Blocks { get; set; } = new();
        public ObservableCollection<string> BlockedBy { get; set; } = new();

        private ICommand? unblockCommand;
        private ICommand? deleteParentChildRelationCommand;

        public ICommand UnblockCommand
        {
            get => GetOrCreateCommand(ref unblockCommand, () => ReactiveCommand.Create<TaskItemViewModel, Unit>(task =>
            {
                if (MainWindow?.Settings.IsSourceMutationBlocked == true) return Unit.Default;
                _taskStorage.Unblock(this, task);
                return Unit.Default;
            }, ObserveSourceAdmission()));
            set { lock (commandInitializationLock) unblockCommand = value; }
        }

        public ICommand DeleteParentChildRelationCommand
        {
            get => GetOrCreateCommand(ref deleteParentChildRelationCommand, () => ReactiveCommand.Create<TaskItemViewModel, Unit>(task =>
            {
                if (MainWindow?.Settings.IsSourceMutationBlocked == true) return Unit.Default;
                _taskStorage.RemoveParentChildConnection(this, task);
                return Unit.Default;
            }, ObserveSourceAdmission()));
            set { lock (commandInitializationLock) deleteParentChildRelationCommand = value; }
        }
        
        public async Task CopyInto(TaskItemViewModel destination)
        {
            if (MainWindow?.Settings.IsSourceMutationBlocked == true) return;
            await _taskStorage.CopyInto(this, [destination]);
        }

        public async Task MoveInto(TaskItemViewModel destination, TaskItemViewModel? source)
        {
            if (MainWindow?.Settings.IsSourceMutationBlocked == true) return;
            await _taskStorage.MoveInto(this, [destination], source);
        }

        public async Task<TaskItemViewModel> CloneInto(TaskItemViewModel destination)
        {
            if (MainWindow?.Settings.IsSourceMutationBlocked == true)
                throw new InvalidOperationException(L10n.Get("SettingsSourceOperationInProgress"));
            return await CloneFunc.Invoke(destination);
        }

        public Task<bool> BlockBy(TaskItemViewModel blocker)
        {
            if (MainWindow?.Settings.IsSourceMutationBlocked == true) return Task.FromResult(false);
            return _taskStorage.Block(this, blocker);
        }

        public IEnumerable<TaskItemViewModel> GetFirstParentsPath()
        {
            var stack = new Stack<TaskItemViewModel>();
            var curent = this;
            while (curent.ParentsTasks.Any())
            {
                curent = curent.ParentsTasks.First();
                stack.Push(curent);
            }

            while (stack.TryPop(out var result))
            {
                yield return result;
            }
        }

        public string GetAllEmoji { get; set; } = "";

        public IReadOnlyList<ParentEmoji> ParentEmojis { get; private set; } = [];

        [AlsoNotifyFor(nameof(HasParentEmojiTrail))]
        public string ParentEmojiTrail { get; set; } = "";

        public bool HasParentEmojiTrail => !string.IsNullOrEmpty(ParentEmojiTrail);

        public string TitleWithoutEmoji => EmojiTextHelper.RemoveEmoji(Title, trimStart: true);


        private sealed record TitleEmoji(string Title, string Emoji);
        private TitleEmoji? titleEmoji;

        public string Emoji
        {
            get
            {
                var title = Title;
                if (!ProbeMemoizeTitleEmoji) return EmojiTextHelper.ExtractEmoji(title);

                var cached = Volatile.Read(ref titleEmoji);
                if (cached is not null && cached.Title == title) return cached.Emoji;

                var emoji = EmojiTextHelper.ExtractEmoji(title);
                Volatile.Write(ref titleEmoji, new TitleEmoji(title, emoji));
                return emoji;
            }
        }

        public string OnlyTextTitle => EmojiTextHelper.RemoveEmoji(Title);

        public IEnumerable<TaskItemViewModel> GetAllParents()
        {
            var visited = new HashSet<string> { Id };
            var orderedParents = new List<TaskItemViewModel>();

            void Traverse(TaskItemViewModel task)
            {
                if (!visited.Add(task.Id))
                    return;

                // Сначала рекурсивно обходим родительские задачи
                foreach (var parent in task.ParentsTasks.OrderBy(m => m.Title).ThenBy(m => m.Id, StringComparer.Ordinal))
                {
                    Traverse(parent);
                }

                // Затем добавляем текущую задачу в список
                orderedParents.Add(task);
            }

            // Начинаем обход с непосредственных родителей текущей задачи
            foreach (var task in ParentsTasks.OrderBy(m => m.Title).ThenBy(m => m.Id, StringComparer.Ordinal))
            {
                Traverse(task);
            }

            return orderedParents;
        }

        [AlsoNotifyFor(nameof(IsHaveRepeater), nameof(RepeaterListMarker), nameof(RepeaterListMarkerToolTip), nameof(SelectedRepeaterTemplate))]
        public RepeaterPatternViewModel? Repeater { get; set; }

        public bool IsHaveRepeater => Repeater != null && Repeater.Type != RepeaterType.None;

        public string RepeaterListMarker => IsHaveRepeater ? "↻" : string.Empty;

        public string? RepeaterListMarkerToolTip => IsHaveRepeater ? Repeater!.Title : null;

        public IReadOnlyList<RepeaterPatternViewModel> Repeaters =>
            LazyInitializer.EnsureInitialized(ref _repeaters, ref _repeaterTemplatesLock, CreateRepeaterTemplates);

        public RepeaterPatternViewModel SelectedRepeaterTemplate
        {
            get
            {
                var templates = Repeaters;
                var repeater = Repeater;
                if (repeater == null || repeater.Type == RepeaterType.None)
                {
                    return templates[0];
                }

                if (repeater.Type == RepeaterType.Weekly)
                {
                    return IsExactWorkDays(repeater) ? templates[2] : templates[3];
                }

                return templates.FirstOrDefault(template => template.Type == repeater.Type) ?? templates[0];
            }
            set
            {
                if (value == null || ReferenceEquals(value, SelectedRepeaterTemplate))
                {
                    return;
                }

                Repeater = new RepeaterPatternViewModel(value.Model);
            }
        }

        private static IReadOnlyList<RepeaterPatternViewModel> CreateRepeaterTemplates() =>
            Array.AsReadOnly(new[]
            {
                new RepeaterPatternViewModel { Type = RepeaterType.None },
                new RepeaterPatternViewModel { Type = RepeaterType.Daily },
                new RepeaterPatternViewModel { Type = RepeaterType.Weekly, WorkDays = true },
                new RepeaterPatternViewModel { Type = RepeaterType.Weekly },
                new RepeaterPatternViewModel { Type = RepeaterType.Monthly },
                new RepeaterPatternViewModel { Type = RepeaterType.Yearly },
            });

        private static bool IsExactWorkDays(RepeaterPatternViewModel repeater) =>
            repeater.Monday &&
            repeater.Tuesday &&
            repeater.Wednesday &&
            repeater.Thursday &&
            repeater.Friday &&
            !repeater.Saturday &&
            !repeater.Sunday;

        /// <summary>
        /// Команды для быстрого выбора дат, ленивая загрузка
        /// </summary>
        public DateCommands Commands => commands ??= new DateCommands(this);

        private void SetWantedFromUi(bool wanted)
        {
            if (Wanted == wanted)
            {
                return;
            }

            Wanted = wanted;

            var childrenTasks = GetChildrenTasks(task => task.Wanted != wanted).ToList();
            ShowModalAndChangeChildrenWanted(NotificationManager, Title, childrenTasks, wanted);
        }

        private void ShowModalAndChangeChildrenWanted(
            INotificationManagerWrapper? notificationManager,
            string taskName,
            List<TaskItemViewModel> childrenTasks,
            bool wanted)
        {
            if (childrenTasks.Count == 0 || notificationManager == null) return;

            notificationManager.Ask(
                L10n.Get("WantedContainedTasksHeader"),
                L10n.Format("WantedContainedTasksMessage", childrenTasks.Count, taskName),
                () =>
                {
                    foreach (var task in childrenTasks)
                    {
                        task.Wanted = wanted;
                    }
                });
        }
        
        private Task ExecuteTrackedArchiveCommandAsync()
        {
            if (MainWindow?.Settings.IsSourceMutationBlocked == true) return Task.CompletedTask;
            var producerCompletion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pendingSavesLock)
            {
                if (!_acceptingSaves)
                {
                    return Task.CompletedTask;
                }

                // Register a placeholder before running user or storage code. SealPendingSaves
                // can therefore close the producer boundary without holding this lock while an
                // async command starts.
                _pendingWriteProducers.Add(producerCompletion.Task);
            }

            return RunTrackedArchiveCommandAsync(producerCompletion);
        }

        private async Task RunTrackedArchiveCommandAsync(TaskCompletionSource producerCompletion)
        {
            try
            {
                await ExecuteArchiveCommandAsync(_writeProducerLifetime.Token);
                producerCompletion.TrySetResult();
            }
            catch (Exception exception)
            {
                producerCompletion.TrySetException(exception);
                throw;
            }
            finally
            {
                lock (_pendingSavesLock)
                {
                    _pendingWriteProducers.Remove(producerCompletion.Task);
                }
            }
        }

        private async Task ExecuteArchiveCommandAsync(CancellationToken cancellationToken)
        {
            var sourceStatus = Status;
            if (sourceStatus == DomainTaskStatus.Completed || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var methodType = sourceStatus == DomainTaskStatus.Archived
                ? ArchiveMethodType.Unarchive
                : ArchiveMethodType.Archive;
            var childrenTasks = methodType == ArchiveMethodType.Unarchive
                ? GetChildrenTasks(static task => task.Status == DomainTaskStatus.Archived).ToList()
                : GetChildrenTasks(static task => task.Status.IsActive()).ToList();
            Task<TaskOperationResult> parentTransition;
            lock (_pendingSavesLock)
            {
                if (!_acceptingSaves || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                parentTransition = methodType == ArchiveMethodType.Unarchive
                    ? TryUnarchiveAsync()
                    : TryTransitionToStatusAsync(DomainTaskStatus.Archived);
            }

            var parentResult = await parentTransition;
            if (!parentResult.Success ||
                cancellationToken.IsCancellationRequested ||
                childrenTasks.Count == 0 ||
                NotificationManager == null)
            {
                return;
            }

            var headerKey = methodType == ArchiveMethodType.Archive
                ? "ArchiveContainedTasksHeader"
                : "UnarchiveContainedTasksHeader";
            var messageKey = methodType == ArchiveMethodType.Archive
                ? "ArchiveContainedTasksMessage"
                : "UnarchiveContainedTasksMessage";

            bool confirmed;
            Task<bool>? confirmationTask = null;
            try
            {
                confirmationTask = NotificationManager.ConfirmAsync(
                    L10n.Get(headerKey),
                    L10n.Format(messageKey, childrenTasks.Count, Title));
                confirmed = await confirmationTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (confirmationTask is not null)
                {
                    _ = ObserveAbandonedConfirmationAsync(confirmationTask);
                }

                return;
            }
            catch (Exception exception)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    NotificationManager.ErrorToast(
                        L10n.Format("TaskStatusCascadeConfirmationFailed", exception.Message));
                }

                return;
            }

            if (!confirmed || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var successCount = 0;
            var failureCount = 0;
            foreach (var child in childrenTasks)
            {
                Task<TaskOperationResult> childTransition;
                lock (_pendingSavesLock)
                {
                    if (!_acceptingSaves || cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    childTransition = methodType == ArchiveMethodType.Unarchive
                        ? child.TryUnarchiveAsync()
                        : child.TryTransitionToStatusAsync(DomainTaskStatus.Archived);
                }

                var childResult = await childTransition;
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                if (childResult.Success)
                {
                    successCount++;
                }
                else
                {
                    failureCount++;
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var summary = L10n.Format("TaskStatusCascadeSummary", successCount, failureCount);
            if (failureCount == 0)
            {
                NotificationManager.SuccessToast(summary);
            }
            else
            {
                NotificationManager.ErrorToast(summary);
            }
        }

        private static async Task ObserveAbandonedConfirmationAsync(Task confirmationTask)
        {
            try
            {
                await confirmationTask;
            }
            catch
            {
                // Lifecycle sealing won the race. Observe a later dialog failure without
                // reviving the archived workflow or surfacing UI after teardown.
            }
        }

        private enum ArchiveMethodType
        {
            Archive = 1,
            Unarchive = 2
        }

        public void Update(TaskItem taskItem)
        {
            if (taskItem == null) throw new ArgumentNullException(nameof(taskItem));
            if (Id != taskItem.Id) throw new InvalidDataException("Id don't match");

            _isUpdatingFromModel = true;
            _completionCriteriaPropertyChangedSubscription.Disposable = Disposable.Empty;
            try
            {
                // Update the backing model without scheduling another persistence round-trip.
                if (IsCanBeCompleted != taskItem.IsCanBeCompleted) IsCanBeCompleted = taskItem.IsCanBeCompleted;
                if (Title != taskItem.Title) Title = taskItem.Title;
                if (Description != taskItem.Description) Description = taskItem.Description;
                if (CreatedDateTime != taskItem.CreatedDateTime) CreatedDateTime = taskItem.CreatedDateTime;
                if (UpdatedDateTime != taskItem.UpdatedDateTime) UpdatedDateTime = taskItem.UpdatedDateTime;
                if (UnlockedDateTime != taskItem.UnlockedDateTime) UnlockedDateTime = taskItem.UnlockedDateTime;
                if (CompletedDateTime != taskItem.CompletedDateTime) CompletedDateTime = taskItem.CompletedDateTime;
                if (ArchiveDateTime != taskItem.ArchiveDateTime) ArchiveDateTime = taskItem.ArchiveDateTime;
                if (StartedDateTime != taskItem.StartedDateTime) StartedDateTime = taskItem.StartedDateTime;
                if (PlannedBeginDateTime != taskItem.PlannedBeginDateTime?.LocalDateTime)
                    PlannedBeginDateTime = taskItem.PlannedBeginDateTime?.LocalDateTime;
                if (PlannedEndDateTime != taskItem.PlannedEndDateTime?.LocalDateTime)
                    PlannedEndDateTime = taskItem.PlannedEndDateTime?.LocalDateTime;
                if (PlannedDuration != taskItem.PlannedDuration) PlannedDuration = taskItem.PlannedDuration;
                if (Importance != taskItem.Importance) Importance = taskItem.Importance;
                if (Wanted != taskItem.Wanted) Wanted = taskItem.Wanted;
                if (Status != taskItem.Status) Status = taskItem.Status;
                SynchronizeCollections(StatusHistory, taskItem.StatusHistory ?? new List<TaskStatusHistoryEntry>());
                SynchronizeCollections(CompletionCriteria, taskItem.CompletionCriteria ?? new List<TaskCompletionCriterion>());
                if (Version != taskItem.Version) Version = taskItem.Version;

                SynchronizeCollections(Blocks, taskItem.BlocksTasks);
                SynchronizeCollections(BlockedBy, taskItem.BlockedByTasks);
                SynchronizeCollections(Contains, taskItem.ContainsTasks);
                SynchronizeCollections(Parents, taskItem.ParentTasks);

                if (taskItem.Repeater != null)
                {
                    if (Repeater != null)
                    {
                        if (!taskItem.Repeater.Equals(Repeater.Model))
                        {
                            Repeater.Model = taskItem.Repeater;
                        }
                    }
                    else
                    {
                        Repeater = new RepeaterPatternViewModel();
                        Repeater.Model = taskItem.Repeater;
                    }
                }
                else
                {
                    if (Repeater != null)
                    {
                        Repeater = null;
                    }
                }
            }
            finally
            {
                _isUpdatingFromModel = false;
                RegisterCompletionCriteriaPropertyChangedSubscription();
            }

            RefreshStatusOptions();
        }

        public bool Update(TaskItem taskItem, long storageRevision)
        {
            if (!TryAcceptStorageRevision(storageRevision))
            {
                return false;
            }

            var pendingEditor = CapturePendingEditorState();
            Update(pendingEditor is { } editor
                ? MergeAuthoritativeStateWithPendingLocalFields(taskItem, editor.Snapshot, editor.Fields)
                : taskItem);
            return true;
        }

        public bool TryAcceptStorageRevision(long storageRevision)
        {
            if (storageRevision <= 0)
            {
                return true;
            }

            while (true)
            {
                var current = Interlocked.Read(ref _appliedStorageRevision);
                if (storageRevision < current)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _appliedStorageRevision, storageRevision, current) == current)
                {
                    return true;
                }
            }
        }

        public static void SynchronizeCollections(ObservableCollection<string> observableCollection, List<string> list)
        {
            if (observableCollection == null)
            {
                throw new ArgumentNullException(nameof(observableCollection));
            }

            if (list == null || list.Count == 0)
            {
                if(observableCollection.Count > 0)
                    observableCollection.Clear();
                return;
            }

            if (observableCollection.Count == 0)
            {
                observableCollection.AddRange(list);
                return;
            }

            var set = new HashSet<string>(list);

            // Удаление элементов, которых нет в HashSet (и, следовательно, в List)
            for (int i = observableCollection.Count - 1; i >= 0; i--)
            {
                if (!set.Contains(observableCollection[i]))
                {
                    observableCollection.RemoveAt(i);
                }
            }

            // Добавление элементов из List, которых нет в ObservableCollection
            // Используем HashSet для проверки наличия элемента для повышения производительности
            var existingItems = new HashSet<string>(observableCollection);
            foreach (var item in list)
            {
                if (!existingItems.Contains(item))
                {
                    observableCollection.Add(item);
                }
            }
        }

        private static void SynchronizeCollections<T>(ObservableCollection<T> observableCollection, List<T> list)
        {
            if (observableCollection == null)
            {
                throw new ArgumentNullException(nameof(observableCollection));
            }

            list ??= new List<T>();
            if (observableCollection.SequenceEqual(list))
            {
                return;
            }

            observableCollection.Clear();
            foreach (var item in list)
            {
                observableCollection.Add(item);
            }
        }

        private void OnCompletionCriteriaChanged()
        {
            if (CanTrackEditableChange)
            {
                MarkEditableChanged(PendingTaskField.CompletionCriteria);
            }

            RegisterCompletionCriteriaPropertyChangedSubscription();
            RefreshStatusOptions();
            SaveCompletionCriteriaIfNeeded();
        }

        private void RegisterCompletionCriteriaPropertyChangedSubscription()
        {
            var subscriptions = new CompositeDisposable();

            foreach (var criterion in CompletionCriteria.OfType<INotifyPropertyChanged>())
            {
                var criterionChanges = Observable
                    .FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                        handler => criterion.PropertyChanged += handler,
                        handler => criterion.PropertyChanged -= handler)
                    .Where(change => string.IsNullOrEmpty(change.EventArgs.PropertyName) ||
                                     change.EventArgs.PropertyName == nameof(TaskCompletionCriterion.Text) ||
                                     change.EventArgs.PropertyName == nameof(TaskCompletionCriterion.IsSatisfied))
                    .Publish();

                subscriptions.Add(criterionChanges
                    .Where(_ => CanTrackEditableChange)
                    .Subscribe(_ => MarkEditableChanged(PendingTaskField.CompletionCriteria)));
                subscriptions.Add(criterionChanges
                    .ObserveOn(RxSchedulers.MainThreadScheduler)
                    .Subscribe(_ => RefreshStatusOptions()));
                subscriptions.Add(criterionChanges
                    .Throttle(PropertyChangedThrottleTimeSpanDefault, RxSchedulers.MainThreadScheduler)
                    .ObserveOn(RxSchedulers.MainThreadScheduler)
                    .Subscribe(_ => SaveCompletionCriteriaIfNeeded()));
                subscriptions.Add(criterionChanges.Connect());
            }

            _completionCriteriaPropertyChangedSubscription.Disposable = subscriptions;
        }

        private void SaveCompletionCriteriaIfNeeded()
        {
            if (!AdmitAutosave())
            {
                return;
            }

            ExecuteSaveCommand();
        }

        private void ExecuteSaveCommand()
        {
            Task saveTask;
            lock (_pendingSavesLock)
            {
                if (!_acceptingSaves)
                {
                    return;
                }

                if (MainWindow?.Settings.IsSourceMutationBlocked == true)
                {
                    _deferredAutosave = HasPendingEditableChanges;
                    return;
                }

                // Admission and producer registration can be separated by a reload click.
                // Recheck under the same boundary used to capture already-running saves.
                if (_isReloading || _requiresStatusReadBack)
                {
                    if (!_isMissingFromStorage) _deferredAutosave = true;
                    return;
                }
                if (_isMissingFromStorage || Volatile.Read(ref _statusOperationCount) > 0) return;

                saveTask = SaveItemCommand.Execute().ToTask();
                TrackPendingSave(saveTask);
            }
        }

        internal void TrackPendingSave(Task saveTask)
        {
            lock (_pendingSavesLock) _pendingSaves.Add(saveTask);
            _ = ObserveSaveCompletionAsync(saveTask);
        }

        internal Task SealPendingSaves()
        {
            Task sealedSnapshot;
            lock (_pendingSavesLock)
            {
                _acceptingSaves = false;
                // A successful retry can persist every edit before the earlier failed save's
                // cleanup continuation runs. That settled failure must not poison teardown.
                // Pending saves, unresolved edits and lifecycle producers still participate.
                var hasPendingEdits = HasPendingEditableChanges;
                var pendingWrites = _pendingSaves
                    .Where(task => !task.IsCompleted || hasPendingEdits)
                    .Concat(_pendingWriteProducers).ToArray();
                sealedSnapshot = _sealedPendingSavesTask ??=
                    SealPendingSavesCoreAsync(pendingWrites);
            }

            lock (_pendingSavesLock)
            {
                // A detached Missing card can be sealed after its cache VM was disposed.
                // Disposal marks this flag under the same lock before disposing the CTS.
                if (!_isDisposed) _writeProducerLifetime.Cancel();
            }
            return sealedSnapshot;
        }

        private async Task SealPendingSavesCoreAsync(IReadOnlyCollection<Task> pendingWrites)
        {
            if (pendingWrites.Count > 0)
            {
                await Task.WhenAll(pendingWrites);
            }

            // Throttled edits may not have started a SaveItemCommand yet. Once the producer
            // boundary is closed, persist that stable final revision before allowing teardown.
            if (_isMissingFromStorage || _isDisposed) return;
            if (_requiresStatusReadBack)
                throw new InvalidOperationException(L10n.Get("TaskStatusOutcomeUnknown"));
            await DrainPendingEditorChangesAsync();

            lock (_editorStateLock)
            {
                if (_editableRevision > _persistedEditableRevision)
                {
                    throw new InvalidOperationException("The task still has unsaved editor changes.");
                }
            }
        }

        public Task WaitForPendingSavesAsync()
        {
            lock (_pendingSavesLock)
            {
                return _pendingSaves.Count == 0
                    ? Task.CompletedTask
                    : Task.WhenAll(_pendingSaves.ToArray());
            }
        }

        private async Task ObserveSaveCompletionAsync(Task saveTask)
        {
            try
            {
                await saveTask;
            }
            catch
            {
                // SaveItemCommand.ThrownExceptions reports the failure to the UI.
            }
            finally
            {
                lock (_pendingSavesLock)
                {
                    _pendingSaves.Remove(saveTask);
                }
            }
        }

        internal void RefreshStatusOptions()
        {
            var options = GetInitializedStatusOptions();
            if (options != null) UpdateStatusOptions(options);
            OnPropertyChanged(nameof(AvailableStatusTransitionOptions));
        }

        private ObservableCollection<TaskStatusOption>? GetInitializedStatusOptions()
        {
            lock (commandInitializationLock) return _statusOptions;
        }

        private void UpdateStatusOptions(ObservableCollection<TaskStatusOption> options)
        {
            var facts = CreateStatusTransitionFacts();
            foreach (var option in options)
            {
                if (option.Status == Status)
                {
                    option.IsEnabled = true;
                    option.ToolTip = option.Title;
                    continue;
                }

                var evaluation = TaskStatusTransitionPolicy.Evaluate(option.Status, facts);
                option.IsEnabled = evaluation.IsAllowed;
                option.ToolTip = evaluation.IsAllowed
                    ? option.Title
                    : GetStatusTransitionDenialMessage(evaluation.Reason);
            }
        }

        internal void RefreshLocalization()
        {
            RefreshStatusOptions();
            if (GetInitializedStatusOptions() is { } options)
            {
                foreach (var option in options) option.RefreshLocalization();
            }

            OnPropertyChanged(nameof(StatusOption));
            OnPropertyChanged(nameof(StatusTitle));
            OnPropertyChanged(nameof(StatusToolTip));
            OnPropertyChanged(nameof(ArchiveCommandTitle));
        }

        public Task<TaskOperationResult> TryTransitionToStatusAsync(
            DomainTaskStatus targetStatus,
            string? author = null) =>
            StartStatusOperationAsync(
                () => _taskStorage.TrySetStatusAsync(Id, targetStatus, author),
                targetStatus);

        private void NotifyTaskOperationState()
        {
            OnPropertyChanged(nameof(IsTaskOperationBusy));
            OnPropertyChanged(nameof(CanChangeTaskStatus));
            OnPropertyChanged(nameof(CanReloadTask));
            OnPropertyChanged(nameof(IsMissingFromStorage));
        }

        public void MarkMissingFromStorage()
        {
            _isMissingFromStorage = true;
            SetTaskOperationError(L10n.Get("TaskReloadMissing"), "TaskNotFound");
            NotifyTaskOperationState();
        }

        private void SetTaskOperationError(string message, string details = "")
        {
            TaskOperationError = message;
            TaskOperationDetails = details;
        }

        public Task<TaskReloadResult> ReloadTaskAsync()
        {
            Task[] pending;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pendingSavesLock)
            {
                if (!CanReloadTask) return Task.FromResult(TaskReloadResult.Failed(TaskReloadFailure.SourceUnavailable));
                _isReloading = true;
                pending = _pendingSaves.ToArray();
                // Seal must wait for the missing/loaded decision before its final editor save.
                // The read itself is never included in the autosaves it waits for.
                _pendingWriteProducers.Add(completion.Task);
            }
            return ExecuteTaskReloadAsync(pending, completion);
        }

        private async Task<TaskReloadResult> ExecuteTaskReloadAsync(Task[] pending, TaskCompletionSource completion)
        {
            NotifyTaskOperationState();
            var loaded = false;
            try
            {
                try { await Task.WhenAll(pending); } catch { /* Failed autosave remains dirty; reading can recover. */ }
                if (_isDisposed) return TaskReloadResult.Failed(TaskReloadFailure.SourceUnavailable);
                var result = await _taskStorage.ReloadTaskAsync(Id);
                if (_isDisposed)
                    return result.Outcome == TaskReloadOutcome.Missing && _isMissingFromStorage
                        ? result
                        : TaskReloadResult.Failed(TaskReloadFailure.SourceUnavailable);
                if (result.Outcome == TaskReloadOutcome.Loaded && result.Snapshot is { } task &&
                    string.Equals(task.Id, Id, StringComparison.Ordinal))
                {
                    // The facade may already have merged this snapshot on the UI context.
                    // Applying it again could overwrite a newer revision-zero server event.
                    if (!result.AppliedToCache) Update(task, result.StorageRevision);
                    _requiresStatusReadBack = false;
                    SetTaskOperationError(string.Empty);
                    loaded = true;
                }
                else if (result.Outcome == TaskReloadOutcome.Missing) MarkMissingFromStorage();
                else SetTaskOperationError(L10n.Get("TaskReloadFailed"), result.Failure.ToString());
                return result;
            }
            catch (Exception)
            {
                SetTaskOperationError(L10n.Get("TaskReloadFailed"), "ReadFailed");
                return TaskReloadResult.Failed();
            }
            finally
            {
                lock (_pendingSavesLock)
                {
                    _isReloading = false;
                    if (loaded && _deferredAutosave && CanAutosave)
                    {
                        _deferredAutosave = false;
                        // Resume the user's autosave event that matured during the read.
                        // Never retry a previous failed save merely because reload succeeded.
                        ExecuteSaveCommand();
                    }
                    if (_isMissingFromStorage) _deferredAutosave = false;
                    _pendingWriteProducers.Remove(completion.Task);
                    completion.TrySetResult();
                }
                RefreshStatusOptions();
                NotifyTaskOperationState();
            }
        }

        public Task TrySelectStatusOptionAsync(DomainTaskStatus targetStatus)
        {
            if (targetStatus == Status)
            {
                return Task.CompletedTask;
            }

            return targetStatus == DomainTaskStatus.Archived
                ? ExecuteTrackedArchiveCommandAsync()
                : TryTransitionToStatusAsync(targetStatus);
        }

        private Task<TaskOperationResult> TryUnarchiveAsync(string? author = null) =>
            StartStatusOperationAsync(
                () => _taskStorage.TryUnarchiveAsync(Id, author),
                requestedStatus: null);

        private Task<TaskOperationResult> StartStatusOperationAsync(
            Func<Task<TaskOperationResult>> execute,
            DomainTaskStatus? requestedStatus)
        {
            var editorWriteCompletion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Task<TaskOperationResult> transitionTask;
            lock (_pendingSavesLock)
            {
                if (MainWindow?.Settings.IsSourceMutationBlocked == true ||
                    !_acceptingSaves || _isReloading || _isMissingFromStorage || _requiresStatusReadBack ||
                    Volatile.Read(ref _statusOperationCount) > 0)
                {
                    return Task.FromResult(TaskOperationResult.Denied(
                        TaskOperationDeniedReason.Create(
                            TaskOperationDeniedKind.StorageFailed,
                            "The task is no longer accepting status operations.",
                            Id,
                            requestedStatus)));
                }

                _pendingWriteProducers.Add(editorWriteCompletion.Task);
                var pendingSaves = _pendingSaves.ToArray();
                transitionTask = ExecuteStatusOperationAsync(
                    execute,
                    requestedStatus,
                    pendingSaves,
                    editorWriteCompletion);
                _pendingSaves.Add(transitionTask);
            }

            _ = ObserveWriteProducerFailureAsync(editorWriteCompletion.Task);
            _ = ObserveSaveCompletionAsync(transitionTask);
            return transitionTask;
        }

        private async Task<TaskOperationResult> ExecuteStatusOperationAsync(
            Func<Task<TaskOperationResult>> execute,
            DomainTaskStatus? requestedStatus,
            IReadOnlyList<Task> pendingSaves,
            TaskCompletionSource editorWriteCompletion)
        {
            Interlocked.Increment(ref _statusOperationCount);
            NotifyTaskOperationState();
            var editorDrainFailed = false;
            Exception? editorDrainException = null;
            long editorDrainRevision = 0;
            try
            {
                TaskOperationResult? result = null;
                try
                {
                    if (pendingSaves.Count > 0)
                    {
                        await Task.WhenAll(pendingSaves);
                    }

                    await DrainPendingEditorChangesAsync();
                }
                catch (Exception exception)
                {
                    editorDrainFailed = true;
                    editorDrainException = exception;
                    editorDrainRevision = GetEditableRevision();
                    result = TaskOperationResult.Denied(
                        TaskOperationDeniedReason.Create(
                            TaskOperationDeniedKind.StorageFailed,
                            exception.Message,
                            Id,
                            requestedStatus));
                }

                if (result is null)
                {
                    try
                    {
                        result = await execute();
                    }
                    catch (Exception exception)
                    {
                        result = TaskOperationResult.Denied(
                            TaskOperationDeniedReason.Create(
                                TaskOperationDeniedKind.StorageFailed,
                                exception.Message,
                                Id,
                                requestedStatus));
                    }

                    if (result.DeniedReason?.Kind == TaskOperationDeniedKind.OutcomeUnknown)
                        _requiresStatusReadBack = true;
                    // A definitive missing result must block writes before draining
                    // edits made while the status command was pending.
                    if (result.DeniedReason?.Kind == TaskOperationDeniedKind.TaskNotFound)
                        MarkMissingFromStorage();

                    if (result.AuthoritativeTask is { } authoritativeTask &&
                        string.Equals(authoritativeTask.Id, Id, StringComparison.Ordinal))
                    {
                        Update(authoritativeTask, result.StorageRevision);
                    }

                    try
                    {
                        if (!_requiresStatusReadBack) await DrainPendingEditorChangesAsync();
                    }
                    catch (Exception exception)
                    {
                        // The status result has already been confirmed by storage. Keep that result
                        // and leave the editor revision dirty so an explicit later save can retry it.
                        editorDrainFailed = true;
                        editorDrainException = exception;
                        editorDrainRevision = GetEditableRevision();
                    }
                }

                if (!result.Success)
                {
                    var message = GetStatusOperationFailureMessage(result);
                    // Structured codes expose the cause without leaking exception text, settings or credentials.
                    if (result.DeniedReason?.Kind == TaskOperationDeniedKind.TaskNotFound)
                        MarkMissingFromStorage();
                    else SetTaskOperationError(message, result.DeniedReason?.StatusTransitionReason?.ToString()
                        ?? result.DeniedReason?.Kind.ToString() ?? "StorageFailed");
                    NotificationManager?.ErrorToast(message);
                }
                else if (editorDrainFailed)
                {
                    SetTaskOperationError(L10n.Get("TaskStatusSaveFailed"), "EditorSaveFailed");
                    NotificationManager?.ErrorToast(L10n.Get("TaskStatusSaveFailed"));
                }
                else SetTaskOperationError(string.Empty);

                RefreshStatusOptions();
                OnPropertyChanged(nameof(StatusOption));
                return result;
            }
            finally
            {
                CompleteEditorWriteProducer(
                    editorWriteCompletion,
                    editorDrainException,
                    editorDrainRevision);
                if (Interlocked.Decrement(ref _statusOperationCount) == 0 &&
                    !editorDrainFailed &&
                    HasPendingEditableChanges &&
                    _acceptingSaves)
                {
                    ExecuteSaveCommand();
                }
                NotifyTaskOperationState();
            }
        }

        private async Task DrainPendingEditorChangesAsync()
        {
            while (CapturePendingEditorState() is { } pendingEditor)
            {
                if (_isMissingFromStorage) return;
                var editorSnapshot = MergeAuthoritativeStateWithPendingLocalFields(
                    Model,
                    pendingEditor.Snapshot,
                    pendingEditor.Fields);
                await _taskStorage.Update(editorSnapshot);
                MarkEditableRevisionPersisted(pendingEditor.Revision, pendingEditor.Fields);
            }
        }

        private void CompleteEditorWriteProducer(
            TaskCompletionSource completion,
            Exception? failure,
            long failedRevision)
        {
            var unresolvedFailure = failure is not null &&
                                    !IsEditableRevisionPersisted(failedRevision);
            if (!unresolvedFailure)
            {
                completion.TrySetResult();
            }
            else
            {
                completion.TrySetException(failure!);
            }

            lock (_pendingSavesLock)
            {
                _pendingWriteProducers.Remove(completion.Task);
            }
        }

        private bool IsEditableRevisionPersisted(long revision)
        {
            lock (_editorStateLock)
            {
                return revision <= _persistedEditableRevision;
            }
        }

        private static async Task ObserveWriteProducerFailureAsync(Task producer)
        {
            try
            {
                await producer;
            }
            catch
            {
                // SealPendingSaves still observes the original faulted task. This observer only
                // prevents an abandoned producer from surfacing as an unobserved exception.
            }
        }

        private static TaskItem MergeAuthoritativeStateWithPendingLocalFields(
            TaskItem authoritative,
            TaskItem editor,
            PendingTaskField pendingFields)
        {
            var merged = TaskItemSnapshot.Clone(authoritative);
            var editorClone = TaskItemSnapshot.Clone(editor);
            if (pendingFields.HasFlag(PendingTaskField.Title)) merged.Title = editorClone.Title;
            if (pendingFields.HasFlag(PendingTaskField.Description)) merged.Description = editorClone.Description;
            if (pendingFields.HasFlag(PendingTaskField.Planning))
            {
                merged.PlannedBeginDateTime = editorClone.PlannedBeginDateTime;
                merged.PlannedEndDateTime = editorClone.PlannedEndDateTime;
                merged.PlannedDuration = editorClone.PlannedDuration;
            }

            if (pendingFields.HasFlag(PendingTaskField.CompletionCriteria))
                merged.CompletionCriteria = editorClone.CompletionCriteria;
            if (pendingFields.HasFlag(PendingTaskField.Repeater)) merged.Repeater = editorClone.Repeater;
            if (pendingFields.HasFlag(PendingTaskField.Importance)) merged.Importance = editorClone.Importance;
            if (pendingFields.HasFlag(PendingTaskField.Wanted)) merged.Wanted = editorClone.Wanted;
            return merged;
        }

        [Flags]
        private enum PendingTaskField
        {
            None = 0,
            Title = 1 << 0,
            Description = 1 << 1,
            Planning = 1 << 2,
            Importance = 1 << 3,
            Wanted = 1 << 4,
            Repeater = 1 << 5,
            CompletionCriteria = 1 << 6
        }

        private readonly record struct PendingEditorState(
            long Revision,
            TaskItem Snapshot,
            PendingTaskField Fields);

        private static PendingTaskField GetPendingTaskField(string? propertyName) => propertyName switch
        {
            nameof(Title) => PendingTaskField.Title,
            nameof(Description) => PendingTaskField.Description,
            nameof(PlannedBeginDateTime) or nameof(PlannedEndDateTime) or nameof(PlannedDuration) =>
                PendingTaskField.Planning,
            nameof(Importance) => PendingTaskField.Importance,
            nameof(Wanted) => PendingTaskField.Wanted,
            nameof(Repeater) => PendingTaskField.Repeater,
            _ => PendingTaskField.None
        };

        private PendingTaskField GetPendingEditableFieldsNoLock()
        {
            var pendingFields = PendingTaskField.None;
            foreach (var field in EnumeratePendingTaskFields(AllPendingTaskFields))
            {
                if (_latestEditableRevisionByField.TryGetValue(field, out var latestRevision) &&
                    (!_persistedEditableRevisionByField.TryGetValue(field, out var persistedRevision) ||
                     latestRevision > persistedRevision))
                {
                    pendingFields |= field;
                }
            }

            return pendingFields;
        }

        private static IEnumerable<PendingTaskField> EnumeratePendingTaskFields(PendingTaskField fields)
        {
            foreach (var field in new[]
                     {
                         PendingTaskField.Title,
                         PendingTaskField.Description,
                         PendingTaskField.Planning,
                         PendingTaskField.Importance,
                         PendingTaskField.Wanted,
                         PendingTaskField.Repeater,
                         PendingTaskField.CompletionCriteria
                     })
            {
                if (fields.HasFlag(field))
                {
                    yield return field;
                }
            }
        }

        private const PendingTaskField AllPendingTaskFields =
            PendingTaskField.Title |
            PendingTaskField.Description |
            PendingTaskField.Planning |
            PendingTaskField.Importance |
            PendingTaskField.Wanted |
            PendingTaskField.Repeater |
            PendingTaskField.CompletionCriteria;

        private void MarkEditableChanged(PendingTaskField fields)
        {
            if (fields == PendingTaskField.None)
            {
                return;
            }

            lock (_pendingSavesLock)
            {
                if (!_acceptingSaves)
                {
                    return;
                }

                var snapshot = TaskItemSnapshot.Clone(Model);
                lock (_editorStateLock)
                {
                    _editableRevision++;
                    _latestEditorSnapshot = snapshot;
                    foreach (var field in EnumeratePendingTaskFields(fields))
                    {
                        _latestEditableRevisionByField[field] = _editableRevision;
                    }
                }
            }
        }

        private PendingEditorState? CapturePendingEditorState()
        {
            lock (_editorStateLock)
            {
                var pendingFields = GetPendingEditableFieldsNoLock();
                if (pendingFields == PendingTaskField.None || _latestEditorSnapshot is null)
                {
                    return null;
                }

                return new PendingEditorState(
                    _editableRevision,
                    TaskItemSnapshot.Clone(_latestEditorSnapshot),
                    pendingFields);
            }
        }

        private long GetEditableRevision()
        {
            lock (_editorStateLock)
            {
                return _editableRevision;
            }
        }

        private void MarkEditableRevisionPersisted(long revision, PendingTaskField persistedFields)
        {
            lock (_editorStateLock)
            {
                if (_persistedEditableRevision < revision)
                {
                    _persistedEditableRevision = revision;
                }

                foreach (var field in EnumeratePendingTaskFields(persistedFields))
                {
                    if (_latestEditableRevisionByField.TryGetValue(field, out var latestRevision) &&
                        latestRevision <= revision)
                    {
                        _persistedEditableRevisionByField[field] = latestRevision;
                    }
                }
            }
        }

        private TaskStatusTransitionFacts CreateStatusTransitionFacts() => new(
            Status,
            IsCanBeCompleted,
            HasFuturePlannedBegin(),
            CompletionCriteria.All(static criterion => criterion.IsSatisfied));

        private string GetStatusOperationFailureMessage(TaskOperationResult result)
        {
            if (result.DeniedReason?.StatusTransitionReason is { } reason)
            {
                return reason is TaskStatusTransitionDenialReason.GraphUnavailableForStart or
                    TaskStatusTransitionDenialReason.GraphUnavailableForCompletion
                    ? GetAuthoritativeGraphTransitionDenialMessage(result, reason)
                    : GetStatusTransitionDenialMessage(reason);
            }

            return result.DeniedReason?.Kind switch
            {
                TaskOperationDeniedKind.OutcomeUnknown => L10n.Get("TaskStatusOutcomeUnknown"),
                TaskOperationDeniedKind.StatusPreconditionFailed => L10n.Get("TaskStatusSourceChanged"),
                TaskOperationDeniedKind.ValidationFailed => L10n.Get("TaskStatusGraphInvalid"),
                TaskOperationDeniedKind.ExecutionStateDenied => L10n.Get("TaskStatusAgentActive"),
                TaskOperationDeniedKind.DescriptionMarkerConflict => L10n.Get("TaskStatusMarkerInvalid"),
                TaskOperationDeniedKind.TaskNotFound => L10n.Get("TaskReloadMissing"),
                _ => L10n.Get("TaskStatusSaveFailed")
            };
        }

        private string GetAuthoritativeGraphTransitionDenialMessage(
            TaskOperationResult result,
            TaskStatusTransitionDenialReason reason)
        {
            var fallbackResourceKey = reason == TaskStatusTransitionDenialReason.GraphUnavailableForStart
                ? "TaskStatusStartGraphBlocked"
                : "TaskStatusCompleteGraphBlocked";
            if (result.Before is null)
            {
                return GetGraphTransitionDenialMessage(fallbackResourceKey);
            }

            var hasContainedTask = result.Before.Reasons.Any(static item =>
                item.Kind == TaskAvailabilityReasonKind.IncompleteContainedTask);
            var hasDirectBlocker = result.Before.Reasons.Any(static item =>
                item.Kind == TaskAvailabilityReasonKind.IncompleteDirectBlocker);
            var hasInheritedBlocker = result.Before.Reasons.Any(static item =>
                item.Kind == TaskAvailabilityReasonKind.IncompleteInheritedBlocker);

            return (hasContainedTask, hasDirectBlocker, hasInheritedBlocker) switch
            {
                (true, _, _) => L10n.Get("TaskStatusContainedTasksBlocked"),
                (false, true, _) => L10n.Get("TaskStatusDirectBlockersBlocked"),
                (false, false, true) => L10n.Get("TaskStatusInheritedBlockersBlocked"),
                _ => L10n.Get(fallbackResourceKey)
            };
        }

        private string GetStatusTransitionDenialMessage(TaskStatusTransitionDenialReason reason)
        {
            return reason switch
            {
                TaskStatusTransitionDenialReason.TerminalCannotStart =>
                    L10n.Get("TaskStatusStartTerminalBlocked"),
                TaskStatusTransitionDenialReason.GraphUnavailableForStart =>
                    GetGraphTransitionDenialMessage("TaskStatusStartGraphBlocked"),
                TaskStatusTransitionDenialReason.FutureDatePreventsStart =>
                    L10n.Get("TaskStatusStartFutureDateBlocked"),
                TaskStatusTransitionDenialReason.TerminalCannotComplete =>
                    L10n.Get("TaskStatusCompleteTerminalBlocked"),
                TaskStatusTransitionDenialReason.GraphUnavailableForCompletion =>
                    GetGraphTransitionDenialMessage("TaskStatusCompleteGraphBlocked"),
                TaskStatusTransitionDenialReason.CompletionCriteriaIncomplete =>
                    L10n.Get("TaskStatusCompleteCriteriaBlocked"),
                TaskStatusTransitionDenialReason.CompletedCannotArchive =>
                    L10n.Get("TaskStatusArchiveCompletedBlocked"),
                TaskStatusTransitionDenialReason.InvalidTargetStatus =>
                    L10n.Get("TaskStatusTransitionBlocked"),
                _ => L10n.Get("TaskStatusTransitionBlocked")
            };
        }

        private string GetGraphTransitionDenialMessage(string fallbackResourceKey)
        {
            return CanTransitionByAvailability(out var detailedReason)
                ? L10n.Get(fallbackResourceKey)
                : detailedReason;
        }

        private void RequestCompletionCriterionFocus(TaskCompletionCriterion criterion)
        {
            CompletionCriterionFocusTargetId = criterion.Id;
            unchecked
            {
                CompletionCriterionFocusRequestVersion++;
            }
        }

        private bool CanTransitionByAvailability(out string reason)
        {
            if (ContainsTasks.Any(static task => task.Status.IsIncompleteForAvailability()))
            {
                reason = L10n.Get("TaskStatusContainedTasksBlocked");
                return false;
            }

            if (BlockedByTasks.Any(static task => task.Status.IsIncompleteForAvailability()))
            {
                reason = L10n.Get("TaskStatusDirectBlockersBlocked");
                return false;
            }

            var visitedTaskIds = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(Id))
            {
                visitedTaskIds.Add(Id);
            }

            if (ParentsTasks.Any(parent =>
                    parent.HasIncompleteBlockerInTaskOrAncestors(visitedTaskIds)))
            {
                reason = L10n.Get("TaskStatusInheritedBlockersBlocked");
                return false;
            }

            reason = string.Empty;
            return true;
        }

        private bool HasIncompleteBlockerInTaskOrAncestors(ISet<string> visitedTaskIds)
        {
            if (string.IsNullOrWhiteSpace(Id) || !visitedTaskIds.Add(Id))
            {
                return false;
            }

            if (BlockedByTasks.Any(static task => task.Status.IsIncompleteForAvailability()))
            {
                return true;
            }

            return ParentsTasks.Any(parent => parent.HasIncompleteBlockerInTaskOrAncestors(visitedTaskIds));
        }

        private bool HasFuturePlannedBegin() =>
            PlannedBeginDateTime.HasValue && PlannedBeginDateTime.Value > DateTime.Now;
    }
}
