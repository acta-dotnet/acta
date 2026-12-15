using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// Proves bad distributed-timing and limit configuration is rejected before a host can boot, and that
/// every violation is reported in one pass so an operator sees all of them at once. The validator runs
/// under ValidateOnStart in production; here it is exercised directly with crafted options.
/// </summary>
public sealed class JobsOptionsValidatorTests
{
    private static readonly JobsOptionsValidator Validator = new();

    private static ValidateOptionsResult Validate(Action<JobsOptions> mutate)
    {
        var options = new JobsOptions();
        mutate(options);
        return Validator.Validate(name: null, options);
    }

    [Fact]
    public void Default_options_pass()
    {
        var result = Validator.Validate(name: null, new JobsOptions());
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void MaxConcurrentExecutors_below_one_fails()
    {
        var result = Validate(o => o.MaxConcurrentExecutors = 0);
        Assert.True(result.Failed);
        Assert.Contains("MaxConcurrentExecutors", result.FailureMessage);
    }

    [Fact]
    public void ConcurrencyKeyBounceDelaySeconds_below_zero_fails()
    {
        var result = Validate(o => o.ConcurrencyKeyBounceDelaySeconds = -1);
        Assert.True(result.Failed);
        Assert.Contains("ConcurrencyKeyBounceDelaySeconds", result.FailureMessage);
    }

    [Fact]
    public void MaxInlinePayloadBytes_below_one_fails()
    {
        var result = Validate(o => o.Advanced.MaxInlinePayloadBytes = 0);
        Assert.True(result.Failed);
        Assert.Contains("MaxInlinePayloadBytes", result.FailureMessage);
    }

    [Fact]
    public void AlertDeliveryMaxRetries_below_one_fails()
    {
        var result = Validate(o => o.AlertDeliveryMaxRetries = 0);
        Assert.True(result.Failed);
        Assert.Contains("AlertDeliveryMaxRetries", result.FailureMessage);
    }

    [Fact]
    public void AlertFailureThreshold_below_one_fails()
    {
        var result = Validate(o => o.AlertFailureThreshold = 0);
        Assert.True(result.Failed);
        Assert.Contains("AlertFailureThreshold", result.FailureMessage);
    }

    [Fact]
    public void AlertReminderInterval_non_positive_fails()
    {
        var result = Validate(o => o.AlertReminderInterval = TimeSpan.Zero);
        Assert.True(result.Failed);
        Assert.Contains("AlertReminderInterval", result.FailureMessage);
    }

    [Fact]
    public void Negative_LeaseTtlSeconds_fails()
    {
        var result = Validate(o => o.Advanced.LeaseTtlSeconds = -5);
        Assert.True(result.Failed);
        Assert.Contains("LeaseTtl, is four heartbeats", result.FailureMessage);
    }

    [Fact]
    public void Negative_WorkerDeadAfter_fails()
    {
        var result = Validate(o => o.Advanced.WorkerDeadAfter = TimeSpan.FromSeconds(-5));
        Assert.True(result.Failed);
        Assert.Contains("WorkerDeadAfter", result.FailureMessage);
    }

    [Fact]
    public void HeartbeatInterval_non_positive_fails()
    {
        var result = Validate(o => o.Advanced.HeartbeatInterval = TimeSpan.Zero);
        Assert.True(result.Failed);
        Assert.Contains("HeartbeatInterval", result.FailureMessage);
    }

    [Fact]
    public void A_heartbeat_under_a_quarter_second_fails_under_its_own_name()
    {
        // The lease is four heartbeats in whole seconds, so under 250 ms it would be zero.
        var result = Validate(o => o.Advanced.HeartbeatInterval = TimeSpan.FromMilliseconds(200));
        Assert.True(result.Failed);
        Assert.Contains("HeartbeatInterval must be at least 250 ms", result.FailureMessage);
        Assert.DoesNotContain("LeaseTtlSeconds", result.FailureMessage);
    }

    [Fact]
    public void Lease_below_twice_heartbeat_fails()
    {
        // Lease 60s, heartbeat 45s: 60 < 90, so a live worker's own jobs would reclaim mid-run.
        var result = Validate(o =>
        {
            o.Advanced.HeartbeatInterval = TimeSpan.FromSeconds(45);
            o.Advanced.LeaseTtlSeconds = 60;
            o.Advanced.WorkerDeadAfter = TimeSpan.FromMinutes(5);
        });
        Assert.True(result.Failed);
        Assert.Contains("LeaseTtl must be >= 2x HeartbeatInterval", result.FailureMessage);
    }

    [Fact]
    public void WorkerDeadAfter_below_thrice_heartbeat_fails()
    {
        // Heartbeat 45s needs dead-after >= 135s; 120s retires a worker that missed two beats.
        var result = Validate(o =>
        {
            o.Advanced.HeartbeatInterval = TimeSpan.FromSeconds(45);
            o.Advanced.LeaseTtlSeconds = 180;
            o.Advanced.WorkerDeadAfter = TimeSpan.FromSeconds(120);
        });
        Assert.True(result.Failed);
        Assert.Contains("WorkerDeadAfter must be >= 3x HeartbeatInterval", result.FailureMessage);
    }

    [Fact]
    public void WorkerDeadAfter_not_above_lease_fails()
    {
        // Dead-after equal to the lease window retires a worker whose leases just lapsed.
        var result = Validate(o =>
        {
            o.Advanced.HeartbeatInterval = TimeSpan.FromSeconds(30);
            o.Advanced.LeaseTtlSeconds = 180;
            o.Advanced.WorkerDeadAfter = TimeSpan.FromSeconds(180);
        });
        Assert.True(result.Failed);
        Assert.Contains("WorkerDeadAfter must be > LeaseTtl:", result.FailureMessage);
    }

    [Fact]
    public void SafetyPollInterval_goes_down_to_100_ms_and_no_lower()
    {
        Assert.True(Validate(o => o.Advanced.SafetyPollInterval = TimeSpan.FromMilliseconds(100)).Succeeded);

        var result = Validate(o => o.Advanced.SafetyPollInterval = TimeSpan.FromMilliseconds(99));
        Assert.True(result.Failed);
        Assert.Contains("SafetyPollInterval must be >= 100ms", result.FailureMessage);
    }

    [Fact]
    public void A_failed_poll_backs_off_the_safety_poll_and_at_least_a_second()
    {
        var options = new JobsOptions();
        Assert.Equal(TimeSpan.FromSeconds(1), options.Advanced.FailedPollBackoff);

        options.Advanced.SafetyPollInterval = TimeSpan.FromMilliseconds(100);
        Assert.Equal(TimeSpan.FromSeconds(1), options.Advanced.FailedPollBackoff);

        options.Advanced.SafetyPollInterval = TimeSpan.FromSeconds(5);
        Assert.Equal(TimeSpan.FromSeconds(5), options.Advanced.FailedPollBackoff);
    }

    [Fact]
    public void SafetyPollInterval_above_one_hour_fails()
    {
        // A likely ms-vs-s unit mistake: an hour-plus idle poll means lost-wake work sits undiscovered.
        var result = Validate(o => o.Advanced.SafetyPollInterval = TimeSpan.FromHours(2));
        Assert.True(result.Failed);
        Assert.Contains("SafetyPollInterval", result.FailureMessage);
    }

    [Fact]
    public void MaxConcurrentExecutors_above_max_fails()
    {
        var result = Validate(o => o.MaxConcurrentExecutors = 100_000);
        Assert.True(result.Failed);
        Assert.Contains("MaxConcurrentExecutors", result.FailureMessage);
    }

    [Fact]
    public void LeaseTtlSeconds_above_one_day_fails()
    {
        var result = Validate(o => o.Advanced.LeaseTtlSeconds = 90_000);
        Assert.True(result.Failed);
        Assert.Contains("LeaseTtl must be <=", result.FailureMessage);
    }

    [Fact]
    public void WorkerDeadAfter_beyond_ceiling_fails()
    {
        // An extreme TimeSpan would overflow the int-second conversion in recovery.
        var result = Validate(o => o.Advanced.WorkerDeadAfter = TimeSpan.FromDays(31));
        Assert.True(result.Failed);
        Assert.Contains("WorkerDeadAfter must be <=", result.FailureMessage);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(47 * 60)]
    [InlineData(24_855 * 24 * 60)]
    public void Retention_of_whole_hours_from_an_hour_to_24855_days_passes(int minutes)
    {
        var result = Validate(o => o.Retention = TimeSpan.FromMinutes(minutes));
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    // The int seconds of a definition's retention_seconds hold 24,855 days and not a day more.
    [Theory]
    [InlineData(59)]
    [InlineData(90)]
    [InlineData(24_856 * 24 * 60)]
    public void Retention_off_the_hour_or_out_of_range_fails(int minutes)
    {
        var result = Validate(o => o.Retention = TimeSpan.FromMinutes(minutes));

        Assert.True(result.Failed);
        Assert.Contains("JobsOptions.Retention must be a whole number of hours from 1 hour to 24855 days", result.FailureMessage);
    }

    [Fact]
    public void Undefined_enum_values_fail()
    {
        // Config binding accepts any numeric literal; an undefined value would otherwise flow into
        // switches as a silent no-match.
        var result = Validate(o =>
        {
            o.AlertChannelValidationMode = (AlertChannelValidationMode)99;
            o.ContractDriftMode = (ContractDriftMode)99;
        });
        Assert.True(result.Failed);
        Assert.Contains("AlertChannelValidationMode", result.FailureMessage);
        Assert.Contains("ContractDriftMode", result.FailureMessage);
    }

    [Fact]
    public void Unspecified_contract_drift_mode_fails()
    {
        var result = Validate(o => o.ContractDriftMode = ContractDriftMode.Unspecified);

        Assert.True(result.Failed);
        Assert.Contains("ContractDriftMode", result.FailureMessage);
    }

    [Fact]
    public void PrefetchSlots_outside_zero_to_64_fails()
    {
        var negative = Validate(o => o.Advanced.PrefetchSlots = -1);
        Assert.True(negative.Failed);
        Assert.Contains("PrefetchSlots", negative.FailureMessage);

        var tooHigh = Validate(o => o.Advanced.PrefetchSlots = 65);
        Assert.True(tooHigh.Failed);
        Assert.Contains("PrefetchSlots", tooHigh.FailureMessage);

        Assert.True(Validate(o => o.Advanced.PrefetchSlots = 0).Succeeded);
        Assert.True(Validate(o => o.Advanced.PrefetchSlots = 64).Succeeded);
    }

    [Fact]
    public void Multiple_violations_are_all_reported()
    {
        var result = Validate(o =>
        {
            o.MaxConcurrentExecutors = -1;
            o.Advanced.MaxInlinePayloadBytes = 0;
        });
        Assert.True(result.Failed);
        var failures = result.Failures!.ToList();
        Assert.Contains(failures, f => f.Contains("MaxConcurrentExecutors"));
        Assert.Contains(failures, f => f.Contains("MaxInlinePayloadBytes"));
    }

    [Fact]
    public void MinConcurrentExecutors_below_one_fails()
    {
        var result = Validate(o => o.MinConcurrentExecutors = 0);
        Assert.True(result.Failed);
        Assert.Contains("MinConcurrentExecutors", result.FailureMessage);
    }

    [Fact]
    public void MinConcurrentExecutors_above_max_fails()
    {
        var result = Validate(o => o.MinConcurrentExecutors = 10_000);
        Assert.True(result.Failed);
        Assert.Contains("MinConcurrentExecutors", result.FailureMessage);
    }

    [Fact]
    public void Low_MaxConcurrentExecutors_clamps_effective_min_and_validates_including_from_configuration()
    {
        var explicitHigher = new JobsOptions { MinConcurrentExecutors = 100, MaxConcurrentExecutors = 50 };
        Assert.True(Validator.Validate(name: null, explicitHigher).Succeeded);
        Assert.Equal(50, explicitHigher.EffectiveMinConcurrentExecutors);

        var fromConfig = new JobsOptions();
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MaxConcurrentExecutors"] = "4" })
            .Build()
            .Bind(fromConfig);
        Assert.True(Validator.Validate(name: null, fromConfig).Succeeded);
        Assert.Equal(4, fromConfig.EffectiveMinConcurrentExecutors);

        var unset = new JobsOptions();
        var raisedMax = new JobsOptions { MaxConcurrentExecutors = 200 };
        var loweredMax = new JobsOptions { MaxConcurrentExecutors = 4 };
        var fixedPool = new JobsOptions { MinConcurrentExecutors = 64, MaxConcurrentExecutors = 64 };

        Assert.True(unset.MinConcurrentExecutors < unset.MaxConcurrentExecutors);
        Assert.Equal(unset.MinConcurrentExecutors, unset.EffectiveMinConcurrentExecutors);
        Assert.Equal(unset.MinConcurrentExecutors, raisedMax.MinConcurrentExecutors);
        Assert.Equal(unset.MinConcurrentExecutors, raisedMax.EffectiveMinConcurrentExecutors);
        Assert.Equal(4, loweredMax.EffectiveMinConcurrentExecutors);
        Assert.True(Validator.Validate(name: null, loweredMax).Succeeded);
        Assert.Equal(64, fixedPool.EffectiveMinConcurrentExecutors);
        Assert.True(Validator.Validate(name: null, fixedPool).Succeeded);
    }

    [Fact]
    public void Advanced_section_binds_from_configuration()
    {
        var options = new JobsOptions();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MinConcurrentExecutors"] = "16",
                    ["MaxConcurrentExecutors"] = "16",
                    ["Advanced:HeartbeatInterval"] = "00:00:10",
                    ["Advanced:SafetyPollInterval"] = "00:00:05",
                    ["Advanced:RunSystemJobs"] = "false",
                    ["Advanced:AllowClockSkew"] = "true",
                    ["Advanced:MaxInlinePayloadBytes"] = "2097152",
                    ["Advanced:PrefetchSlots"] = "8",
                }
            )
            .Build();
        config.Bind(options);

        Assert.Equal(16, options.MaxConcurrentExecutors);
        Assert.Equal(16, options.MinConcurrentExecutors);
        Assert.Equal(16, options.EffectiveMinConcurrentExecutors);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Advanced.HeartbeatInterval);
        Assert.Equal(TimeSpan.FromSeconds(40), options.Advanced.LeaseTtl);
        Assert.Equal(TimeSpan.FromSeconds(70), options.Advanced.WorkerDeadAfter);
        Assert.Equal(TimeSpan.FromSeconds(5), options.Advanced.SafetyPollInterval);
        Assert.False(options.Advanced.RunSystemJobs);
        Assert.True(options.Advanced.AllowClockSkew);
        Assert.Equal(2_097_152, options.Advanced.MaxInlinePayloadBytes);
        Assert.Equal(8, options.Advanced.PrefetchSlots);
        Assert.True(Validator.Validate(name: null, options).Succeeded);
    }
}
