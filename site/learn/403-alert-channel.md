# How to deliver alerts with a transport of your own

A transport is the code that carries an alert out: to a pager, a chat room, an SMS gateway. Register an `IAlertTransport`, and a channel names it by its kind.

## 1. Write the transport

`SendAsync` gets the alert and the channel it is for, and answers how the send went instead of throwing: `Delivered`, `Retryable` for a send to try again after a backoff, or `Permanent` for one to give up on. A send has ten seconds, so pass the token on.

`alert-channel.cs` (excerpt):

```csharp
public sealed class PagerTransport(FakePager pager) : IAlertTransport
{
    public string TransportKind => "pager";

    public async Task<AlertSendStatus> SendAsync(AlertNotification alert, AlertTarget target, CancellationToken ct)
    {
        var accepted = await pager.PageAsync(target.Endpoint, $"[{alert.Severity}] {alert.Title}", ct);
        return accepted ? AlertSendStatus.Delivered : AlertSendStatus.Retryable;
    }
}
```

## 2. Register it

Acta finds every `IAlertTransport` the app registers, beside its built-in `log` and `slack-webhook`.

The lines that matter:

```csharp
builder.Services.AddSingleton<IAlertTransport, PagerTransport>();
```

In `alert-channel.cs` (excerpt):

```csharp
[assembly: JobNamespace("alert-channel")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSingleton<FakePager>();

builder.Services.AddSingleton<IAlertTransport, PagerTransport>();
```

## 3. Declare a channel that names its kind

The second argument is the transport's `TransportKind`. The endpoint is handed to the transport with every send, and stays in the app's configuration: the database stores the channel's name alone.

The lines that matter:

```csharp
w.AddAlertChannel("on-call", "pager", endpoint: "pager://on-call");
```

In `alert-channel.cs` (excerpt):

```csharp
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<AlertChannelJobs>(w =>
    {
        w.AddAlertChannel("on-call", "pager", endpoint: "pager://on-call");
    });
});

using var host = builder.Build();
await host.StartAsync();
```

## 4. Name the channel when you raise the alert

Without a channel name the alert goes to the namespace's `default` channel, which logs.

The lines that matter:

```csharp
await ctx.AlertAsync(
    title: $"Low disk space on {input.Server}",
    message: $"Only {input.FreePercent}% free on {input.Server}.",
    severityCode: AlertSeverityCode.Error,
    channelName: "on-call"
);
```

In `alert-channel.cs` (excerpt):

```csharp
public static class CheckDiskSpaceJob
{
    [Job("check-disk-space")]
    public static async Task Handle(CheckDiskSpace input, JobContext ctx)
    {
        if (input.FreePercent < 10)
        {
            await ctx.AlertAsync(
                title: $"Low disk space on {input.Server}",
                message: $"Only {input.FreePercent}% free on {input.Server}.",
                severityCode: AlertSeverityCode.Error,
                channelName: "on-call"
            );
        }
    }
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/403-alert-channel
```

Its output must contain:

```text
The pager got: pager://on-call [Error] Low disk space on db-server
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The built-in transports are `log` and `slack-webhook`. One of your own is an `IAlertTransport` registered in DI, and a channel names it by its `TransportKind`.
- `SendAsync` answers `Delivered`, `Retryable` or `Permanent` rather than throwing. A retryable send is tried again for a few minutes and then settles `Failed`; a permanent one settles `Failed` at once.
- A send has ten seconds. One that has not answered by then is cancelled and retried, so honor the token and never block the caller.
- Delivery is at least once: a transport can be handed an alert it already sent, after a send whose answer was lost.
- Alerts are delivered by a pass that runs about once a minute, not at the moment the handler raises them.
- Endpoints and credentials stay in configuration. The database stores the channel's name, never where it leads.
- A channel's `MinSeverity`, or `Enabled = false`, suppresses delivery before the transport is asked. To send to Slack, no transport of your own is needed: [Route alerts to Slack from configuration](/learn/405-real-alert-routing.md).
- The name in `[Job("check-disk-space")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `CheckDiskSpace` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `check-disk-space-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The paging service answers 503 for a moment. What should `SendAsync` do?
   - a) Throw, so the alert pass sees the failure
   - b) Answer `Retryable`, so the send is tried again after a backoff
   - c) Answer `Permanent`, so the alert is not sent twice
   - Answer: b. A transport reports an expected failure in its answer; `Permanent` is for a send that can never work, such as a bad endpoint.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/403-alert-channel/alert-channel.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to route alerts to Slack from configuration](/learn/405-real-alert-routing.md)
