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
    public CalendarRoleCode Binding { get; init; }

    /// <summary>The schedule's status.</summary>
    public ScheduleStatusCode Status { get; init; }

    /// <summary>How the schedule delivers work: by firing the definition's permanent job, or by enqueueing a new job for each occurrence.</summary>
    public ScheduledDeliveryCode ScheduledDelivery { get; init; }

    public ListCalendarDependentsItem(
        string JobNamespace,
        string JobName,
        string ScheduleName,
        CalendarRoleCode Binding,
        ScheduleStatusCode Status,
        ScheduledDeliveryCode ScheduledDelivery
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
