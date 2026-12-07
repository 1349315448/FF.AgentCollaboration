namespace FF.AgentCollaboration.Domain;

internal sealed record IdleSleepPreference(int? IdleSleepMinutes)
{
    internal const int DefaultMinutes = 20;

    internal static bool IsValid(int? minutes) => minutes is 0 or >= 5 and <= 1440;

    internal int Validate() => IsValid(IdleSleepMinutes) && IdleSleepMinutes is int minutes
        ? minutes
        : throw new WorkbenchError("请输入 0 或 5–1440 之间的整数");
}
