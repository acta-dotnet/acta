namespace Acta;

/// <summary>
/// A schedule that names the calendar family: where it is, how it names the family, its status, and how its definition delivers work. A
/// shared family's dependents span namespaces.
/// </summary>
public sealed class ListCalendarDependentsItem
{
    /// <summary>The namespace of the schedule's definition.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The name of the schedule's definition.</summary>
    public string JobName { get; init; }

    /// <summary>The schedule's name within its definition.</summary>
    public string ScheduleName { get; init; }

    /// <summary>The role in which the schedule names the family.</summary>
    public CalendarRole Binding { get; init; }

    /// <summary>The schedule's status.</summary>
    public ScheduleStatus Status { get; init; }

    /// <summary>How the schedule delivers work: by firing the definition's permanent job, or by enqueueing a new job for each occurrence.</summary>
    public ScheduledDelivery ScheduledDelivery { get; init; }

    public ListCalendarDependentsItem(
        string JobNamespace,
        string JobName,
        string ScheduleName,
        CalendarRole Binding,
        ScheduleStatus Status,
        ScheduledDelivery ScheduledDelivery
    )
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.ScheduleName = ScheduleName;
        this.Binding = Binding;
        this.Status = Status;
        this.ScheduledDelivery = ScheduledDelivery;
    }
}
