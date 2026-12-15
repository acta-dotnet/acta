namespace Acta;

public static partial class JobStatusExtensions
{
    extension(JobStatus value)
    {
        public bool IsFinished => value is JobStatus.Succeeded or JobStatus.Failed or JobStatus.Cancelled;
    }
}
