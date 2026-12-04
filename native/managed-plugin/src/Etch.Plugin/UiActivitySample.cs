namespace Etch.Plugin;

internal sealed record UiActivitySample(
    DateTimeOffset SampledUtc, int ProcessDepth, string[] StatusText, double? Progress, bool? Marquee,
    int MessageCount, int MaxErrorLevel, bool PopupVisible, string? PopupTitle, string? PopupClass, string? SampleError = null);
