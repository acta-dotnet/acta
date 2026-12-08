namespace Acta;

/// <summary>One succeeded step row for replay preloading, in SELECT order.</summary>
internal sealed class ListSucceededJobStepsItem
{
    public readonly string StepName;
    public readonly byte ResultFormatId;
    public readonly byte[]? Result;

    public ListSucceededJobStepsItem(string StepName, byte ResultFormatId, byte[]? Result)
    {
        this.StepName = StepName;
        this.ResultFormatId = ResultFormatId;
        this.Result = Result;
    }
}
