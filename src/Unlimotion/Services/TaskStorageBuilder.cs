using System;
using AutoMapper;
using Microsoft.Extensions.Configuration;
using Unlimotion.TaskTree;
using Unlimotion.ViewModel;

namespace Unlimotion.Services;

public sealed class TaskStorageBuilder : ITaskStorageBuilder
{
    private readonly IConfiguration configuration;
    private readonly INotificationManagerWrapper? notificationManager;
    private readonly Func<string?>? startupCheckpointDirectoryProvider;

    public TaskStorageBuilder(
        IConfiguration configuration,
        IMapper mapper,
        INotificationManagerWrapper? notificationManager = null,
        Func<string?>? defaultStoragePathProvider = null,
        Func<string?>? startupCheckpointDirectoryProvider = null)
        : this(configuration, notificationManager, startupCheckpointDirectoryProvider)
    {
        _ = mapper;
        _ = defaultStoragePathProvider;
    }

    internal static TaskStorageBuilder CreateForClient(
        IConfiguration configuration,
        INotificationManagerWrapper? notificationManager,
        Func<string?>? startupCheckpointDirectoryProvider) =>
        new(configuration, notificationManager, startupCheckpointDirectoryProvider);

    private TaskStorageBuilder(
        IConfiguration configuration,
        INotificationManagerWrapper? notificationManager,
        Func<string?>? startupCheckpointDirectoryProvider)
    {
        this.configuration = configuration;
        this.notificationManager = notificationManager;
        this.startupCheckpointDirectoryProvider = startupCheckpointDirectoryProvider;
    }

    public TaskStorageBuildResult Build(TaskStorageBuildRequest request)
    {
        var descriptor = request.Descriptor;
        return descriptor.Kind == TaskSourceKind.Server
            ? BuildServerStorage(request)
            : BuildFileStorage(request);
    }

    private TaskStorageBuildResult BuildFileStorage(TaskStorageBuildRequest request)
    {
        var storagePath = ResolveStoragePath(request.Descriptor.Path);
        var fileStorage = new FileStorage(storagePath, watcher: request.EnableWatcher, notificationManager,
            startupCheckpointDirectory: request.EnableWatcher ? startupCheckpointDirectoryProvider?.Invoke() : null);
        fileStorage.Watcher?.SetEnable(false);
        var taskTreeManager = new TaskTreeManager(fileStorage);
        var taskStorage = new UnifiedTaskStorage(taskTreeManager, request.TaskContext);
        return new TaskStorageBuildResult(taskStorage, fileStorage.Watcher);
    }

    private TaskStorageBuildResult BuildServerStorage(TaskStorageBuildRequest request)
    {
        var serverStorage = new ServerStorage(
            request.Descriptor.Url,
            configuration,
            request.ServerSettings,
            request.PersistServerSettings);
        var taskTreeManager = new TaskTreeManager(serverStorage);
        var taskStorage = new UnifiedTaskStorage(taskTreeManager, request.TaskContext);
        return new TaskStorageBuildResult(taskStorage, watcher: null);
    }

    private string ResolveStoragePath(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        throw new InvalidOperationException(
            "A configured local task space must provide an explicit storage folder.");
    }
}
