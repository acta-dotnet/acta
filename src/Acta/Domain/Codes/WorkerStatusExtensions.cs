namespace Acta;

public static partial class WorkerStatusExtensions
{
    extension(WorkerStatus value)
    {
        public bool IsFinished => value is WorkerStatus.Stopped or WorkerStatus.Dead;
    }
}
