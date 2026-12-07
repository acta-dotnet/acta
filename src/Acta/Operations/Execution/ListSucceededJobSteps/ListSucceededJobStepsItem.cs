namespace Acta;

/// <summary>One succeeded step row for replay preloading, in SELECT order.</summary>
internal sealed record ListSucceededJobStepsItem(string StepName, byte ResultFormatId, byte[]? Result);
