using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unlimotion.Domain;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Unlimotion.Storage.Checkpoints;

internal static partial class CheckpointModel
{
    // These are also a default-audit allowlist: additions require deliberate review, not automatic cache eligibility.
    private static readonly Dictionary<Type, string> AuditedProperties = new()
    {
        [typeof(TaskItem)] = "AgentExecution:AgentExecutionRecord,BlockedByTasks:List<String>,BlocksTasks:List<String>,CompletionCriteria:List<TaskCompletionCriterion>,ContainsTasks:List<String>,CreatedDateTime:DateTimeOffset,Description:String,ExtensionData:IDictionary<String,JToken>,Id:String,Importance:Int32,IsCanBeCompleted:Boolean,ParentTasks:List<String>,PlannedBeginDateTime:Nullable<DateTimeOffset>,PlannedDuration:Nullable<TimeSpan>,PlannedEndDateTime:Nullable<DateTimeOffset>,Repeater:RepeaterPattern,Status:TaskStatus,StatusHistory:List<TaskStatusHistoryEntry>,Title:String,UnlockedDateTime:Nullable<DateTimeOffset>,UpdatedDateTime:Nullable<DateTimeOffset>,UserId:String,Version:Int32,Wanted:Boolean",
        [typeof(TaskStatusHistoryEntry)] = "Author:String,ChangedAt:DateTimeOffset,ExtensionData:IDictionary<String,JToken>,Status:TaskStatus",
        [typeof(TaskCompletionCriterion)] = "ExtensionData:IDictionary<String,JToken>,Id:String,IsSatisfied:Boolean,Text:String",
        [typeof(RepeaterPattern)] = "AfterComplete:Boolean,ExtensionData:IDictionary<String,JToken>,Pattern:List<Int32>,Period:Int32,Type:RepeaterType",
        [typeof(AgentExecutionRecord)] = "AgentId:String,AuditTruncated:Boolean,ClaimedAt:DateTimeOffset,LeaseId:String,PreviousAttempts:List<AgentExecutionAttempt>,Questions:List<AgentExecutionQuestion>,ReleaseReason:String,ReleasedAt:Nullable<DateTimeOffset>,Result:AgentExecutionResult,State:AgentExecutionState,UpdatedAt:DateTimeOffset",
        [typeof(AgentExecutionQuestion)] = "Answer:String,AnsweredAt:Nullable<DateTimeOffset>,AskedAt:DateTimeOffset,Id:String,Text:String",
        [typeof(AgentExecutionResult)] = "Links:List<String>,RecordedAt:DateTimeOffset,Summary:String",
        [typeof(AgentExecutionAttempt)] = "AgentId:String,ClaimedAt:DateTimeOffset,CompletedAt:Nullable<DateTimeOffset>,LeaseId:String,ReleaseReason:String,ReleasedAt:Nullable<DateTimeOffset>,State:AgentExecutionState,UpdatedAt:DateTimeOffset"
    };

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(TaskItem))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(TaskStatusHistoryEntry))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(TaskCompletionCriterion))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RepeaterPattern))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(AgentExecutionRecord))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(AgentExecutionQuestion))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(AgentExecutionResult))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(AgentExecutionAttempt))]
    public static string Context(Type storageType)
    {
        foreach (var pair in AuditedProperties)
        {
            var actual = string.Join(',', pair.Key.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() == null)
                .OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => p.Name + ":" + Name(p.PropertyType)));
            CacheCodec.Check(actual == pair.Value && pair.Key.GetFields(BindingFlags.Instance | BindingFlags.Public).Length == 0,
                "Unaudited model/default schema: " + pair.Key.Name + ": " + actual);
        }
        var assemblies = new[] { typeof(CheckpointModel).Assembly, typeof(TaskItem).Assembly,
            typeof(Unlimotion.TaskTree.TaskGraphReadResult).Assembly, typeof(JsonConvert).Assembly,
            typeof(object).Assembly }.Concat(StorageAssemblies(storageType)).Distinct().OrderBy(a => a.FullName, StringComparer.Ordinal);
        return JsonSerializer.Serialize(new
        {
            encoding = 2, eligibility = 1, validation = 1, schema = AuditedProperties.Values.ToArray(),
            runtime = RuntimeInformation.FrameworkDescription, platform = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            assemblies = assemblies.Select(a => new { name = a.FullName, mvid = a.ManifestModule.ModuleVersionId }),
            timezone = TimeZoneInfo.Local.ToSerializedString()
        });
    }

    private static string Name(Type type) => type.IsGenericType
        ? type.Name.Split('`')[0] + "<" + string.Join(',', type.GetGenericArguments().Select(Name)) + ">" : type.Name;

    private static IEnumerable<Assembly> StorageAssemblies(Type type)
    {
        for (Type? current = type; current != null; current = current.BaseType) yield return current.Assembly;
    }

    // Only JValue can contain DateTime in the audited persisted schema; typed dates are DateTimeOffset.
    public static long[][] LocalDates(IEnumerable<TaskItem> tasks)
    {
        var result = new List<long[]>();
        void Token(JToken? token)
        {
            if (token is JValue { Value: DateTime date }) result.Add([date.Ticks, (long)date.Kind, date.ToUniversalTime().Ticks, date.ToBinary()]);
            else if (token is JContainer container) foreach (var child in container.Children()) Token(child);
        }
        void Extensions(IDictionary<string, JToken>? values)
        {
            if (values != null) foreach (var p in values.OrderBy(p => p.Key, StringComparer.Ordinal)) Token(p.Value);
        }
        foreach (var task in tasks)
        {
            Extensions(task.ExtensionData);
            foreach (var entry in task.StatusHistory ?? []) if (entry != null) Extensions(entry.ExtensionData);
            foreach (var item in task.CompletionCriteria ?? []) if (item != null) Extensions(item.ExtensionData);
            if (task.Repeater != null) Extensions(task.Repeater.ExtensionData);
        }
        return result.ToArray();
    }

    public static bool SameDates(long[][] left, long[][] right) => left.Length == right.Length &&
        left.Zip(right).All(p => p.First.SequenceEqual(p.Second));
}
