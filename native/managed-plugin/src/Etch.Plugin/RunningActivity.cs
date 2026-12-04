namespace Etch.Plugin;

internal sealed record RunningActivity(string JobId, string Action, DateTimeOffset StartedUtc);
