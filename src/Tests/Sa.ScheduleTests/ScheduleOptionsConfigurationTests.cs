using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.Schedule;
using Sa.Schedule.Settings;

namespace Sa.ScheduleTests;

/// <summary>
/// The 0.16.0 configuration overlay: <c>AddSaSchedule</c> binds <see cref="ScheduleOptions"/>
/// from a configuration section and applies it on top of the code-registered jobs —
/// configuration wins (both directions for the boolean flags <c>Disabled</c>, <c>Immediate</c>,
/// <c>IsRunOnce</c>), unknown keys are ignored,
/// and the validator fails fast on malformed values.
/// </summary>
public sealed class ScheduleOptionsConfigurationTests
{
    private static readonly DateTimeOffset From = new(2026, 10, 6, 10, 0, 0, TimeSpan.Zero);

    private sealed class Job1 : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class Job2 : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private static IServiceCollection NewServices(
        Action<IScheduleBuilder>? configure = null,
        IDictionary<string, string?>? entries = null,
        string? configSectionPath = "Schedule")
    {
        var services = new ServiceCollection();

        if (entries is not null)
        {
            services.AddSingleton<IConfiguration>(
                new ConfigurationBuilder().AddInMemoryCollection(entries).Build());
        }

        // Сахар: секция теперь живёт внутри того же configure-делегата.
        services.AddSaSchedule(
            configSectionPath is null
                ? configure
                : b =>
                {
                    configure?.Invoke(b);
                    b.FromConfiguration(configSectionPath);
                });

        return services;
    }

    private static IScheduleSettings BuildSettings(
        Action<IScheduleBuilder>? configure = null,
        IDictionary<string, string?>? entries = null,
        string? configSectionPath = "Schedule")
        => NewServices(configure, entries, configSectionPath)
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>();

    private static IJobSettings GetJob(IScheduleSettings settings, string name)
        => settings.GetJobSettings().Single(c => c.Properties.JobName == name);

    private static DateTimeOffset? Next(IJobSettings job)
        => job.Properties.Timing?.GetNextOccurrence(From);

    [Fact]
    public void Section_WinsOverCode_ForTimingAndInitialDelay()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>()
                .WithName("J1")
                .EveryTime(TimeSpan.FromSeconds(10))
                .WithInitialDelay(TimeSpan.FromSeconds(99)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Every"] = "00:00:30",
                ["Schedule:Jobs:J1:InitialDelay"] = "00:01:00",
            });

        var job = GetJob(settings, "J1");

        Assert.Equal(From.AddSeconds(30), Next(job));
        Assert.Equal(TimeSpan.FromSeconds(60), job.Properties.InitialDelay);
    }

    [Fact]
    public void ScopeAndHistory_ConfigurationOverridesBuilder()
    {
        var settings = BuildSettings(b => b.AddJob<Job1>().WithName("J1")
            .WithScopeLifetime(JobScopeLifetime.PerIteration).WithHistoryCapacity(5),
            new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:ScopeLifetime"] = "PerRun",
                ["Schedule:Jobs:J1:HistoryCapacity"] = "0"
            });
        var properties = GetJob(settings, "J1").Properties;
        Assert.Equal(JobScopeLifetime.PerRun, properties.ScopeLifetime);
        Assert.Equal(0, properties.HistoryCapacity);
    }

    [Theory]
    [InlineData("ScopeLifetime", "42")]
    [InlineData("HistoryCapacity", "-1")]
    public void InvalidScopeOrHistory_FailsValidation(string key, string value)
    {
        var error = Assert.Throws<OptionsValidationException>(() => BuildSettings(
            b => b.AddJob<Job1>().WithName("J1"),
            new Dictionary<string, string?> { [$"Schedule:Jobs:J1:{key}"] = value }));
        Assert.Contains(key, error.Message);
    }

    [Fact]
    public void InvalidScopeOrHistory_FailsRegistration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            NewServices(b => b.AddJob<Job1>().WithScopeLifetime((JobScopeLifetime)42)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            NewServices(b => b.AddJob<Job1>().WithHistoryCapacity(-1)));
    }

    [Fact]
    public void DisabledTrue_ExcludesJob()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1").EveryTime(TimeSpan.FromSeconds(1)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Disabled"] = "true",
            });

        Assert.Empty(settings.GetJobSettings());
    }

    [Fact]
    public void DisabledFalse_ReEnablesCodeDisabledJob()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1").Disable().EveryTime(TimeSpan.FromSeconds(1)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Disabled"] = "false",
            });

        var job = GetJob(settings, "J1");

        Assert.False(job.Properties.Disabled);
        Assert.Equal(From.AddSeconds(1), Next(job));
    }

    [Fact]
    public void JobWithoutName_IsMatchedByTypeFullName()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job2>().EveryTime(TimeSpan.FromSeconds(1)),
            entries: new Dictionary<string, string?>
            {
                [$"Schedule:Jobs:{typeof(Job2).FullName}:Every"] = "00:00:05",
            });

        var job = settings.GetJobSettings().Single();

        Assert.Equal(From.Add(TimeSpan.FromSeconds(5)), Next(job));
    }

    [Fact]
    public void UnknownJobKey_IsIgnored()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1").EveryTime(TimeSpan.FromSeconds(10)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:NotRegistered:Every"] = "00:05:00",
            });

        Assert.Equal(From.AddSeconds(10), Next(GetJob(settings, "J1")));
    }

    [Fact]
    public void UnknownProperty_IsIgnored()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1").EveryTime(TimeSpan.FromSeconds(10)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:EveryTypo"] = "00:05:00",
            });

        Assert.Equal(From.AddSeconds(10), Next(GetJob(settings, "J1")));
    }

    [Fact]
    public void JobNameWithSpaces_Binds()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("Cleanup job").EveryTime(TimeSpan.FromSeconds(10)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:Cleanup job:Every"] = "00:00:05",
            });

        Assert.Equal(From.AddSeconds(5), Next(GetJob(settings, "Cleanup job")));
    }

    [Fact]
    public void Cron_ReplacesCodeTiming()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1").EveryTime(TimeSpan.FromSeconds(10)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Cron"] = "0 3 * * *",
            });

        var job = GetJob(settings, "J1");

        Assert.Equal("cron", job.Properties.Timing?.TimingName);
        Assert.Equal(new DateTimeOffset(2026, 10, 7, 3, 0, 0, TimeSpan.Zero), Next(job));
    }

    [Fact]
    public void Cron_SixFieldExpression_FiresOnSeconds()
    {
        // The config path detects the format the same way the code does: a leading seconds
        // field switches the timing to second precision.
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1"),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Cron"] = "*/30 * * * * *",
            });

        Assert.Equal(From.AddSeconds(30), Next(GetJob(settings, "J1")));
    }

    [Fact]
    public void UserConfigure_HasLastWordOverSection()
    {
        var settings = BuildSettings(
            configure: b =>
            {
                b.AddJob<Job1>().WithName("J1").EveryTime(TimeSpan.FromSeconds(10));
                b.Options(o => o.Configure(opts => opts.Jobs["J1"].Every = TimeSpan.FromMinutes(1)));
            },
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Every"] = "00:30:00",
            });

        Assert.Equal(From.AddMinutes(1), Next(GetJob(settings, "J1")));
    }

    [Fact]
    public void Validator_CronAndEveryTogether_FailsOnResolve()
    {
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Cron"] = "0 3 * * *",
                ["Schedule:Jobs:J1:Every"] = "00:05:00",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.Contains("mutually exclusive", ex.Message);
    }

    [Fact]
    public void Validator_MalformedCron_FailsOnResolve()
    {
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Cron"] = "definitely not cron",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.Contains("not a valid", ex.Message);
    }

    [Fact]
    public void Validator_UnsatisfiableCron_FailsOnResolve()
    {
        // Strict calendar validation on the config path: 31 April never exists, so the job
        // would silently abort its loop on the first GetNextOccurrence == null.
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Cron"] = "0 0 31 4 *",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.Contains("no valid day", ex.Message);
    }

    [Fact]
    public void Validator_LeapDayCron_IsAccepted()
    {
        // 29 February is reachable inside the 28-year horizon, so strict validation must
        // not reject it.
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1"),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Cron"] = "0 0 29 2 *",
            });

        Assert.Equal(
            new DateTimeOffset(2028, 2, 29, 0, 0, 0, TimeSpan.Zero),
            Next(GetJob(settings, "J1")));
    }

    [Fact]
    public void Validator_NonPositiveEvery_FailsOnResolve()
    {
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Every"] = "00:00:00",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.Contains("greater than zero", ex.Message);
    }

    [Fact]
    public void Validator_NegativeInitialDelay_FailsOnResolve()
    {
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:InitialDelay"] = "-00:00:05",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.Contains("must not be negative", ex.Message);
    }

    [Fact]
    public void TimeSpanConstantFormatOnly_NonConstantForm_FailsOnResolve()
    {
        // The binder parses TimeSpan in the constant form ([d.]hh:mm:ss) only — "5m" is not it.
        // An unparseable value surfaces as an InvalidOperationException wrapping a
        // FormatException when the options are first read, i.e. at host startup.
        var ex = Assert.Throws<InvalidOperationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Every"] = "5m",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.IsType<FormatException>(ex.InnerException);
    }

    [Fact]
    public void SecondConfiguringCall_Throws()
    {
        var services = NewServices(configSectionPath: "Schedule");

        Assert.Throws<InvalidOperationException>(
            () => services.AddSaSchedule(b => b.FromConfiguration("Schedule")));

        Assert.Throws<InvalidOperationException>(
            () => services.AddSaSchedule(b => b.Options(o => o.Configure(_ => { }))));
    }

    [Fact]
    public void AddJob_DuplicateExplicitIdForDifferentTypes_ThrowsAtRegistration()
    {
        // The duplicate used to be noticed only when IScheduleSettings was resolved
        // (host start), with a generic "same key" exception. It now fails inside
        // AddSaSchedule, naming the id and both types.
        var id = Guid.NewGuid();
        var services = new ServiceCollection();

        var ex = Assert.Throws<ArgumentException>(() =>
            services.AddSaSchedule(b =>
            {
                b.AddJob<Job1>(id);
                b.AddJob<Job2>(id);
            }));

        Assert.Contains(id.ToString(), ex.Message);
        Assert.Contains(nameof(Job1), ex.Message);
        Assert.Contains(nameof(Job2), ex.Message);
    }

    [Fact]
    public void AddJob_SameExplicitIdForSameType_StillAccumulates()
    {
        var id = Guid.NewGuid();
        var services = new ServiceCollection();

        var ex = Record.Exception(() => services.AddSaSchedule(b =>
        {
            b.AddJob<Job1>(id);
            b.AddJob<Job1>(id);
        }));

        Assert.Null(ex);
    }

    [Fact]
    public void AddJob_SameIdInDifferentSchedules_IsAllowed()
    {
        // The guard is per schedule: two schedules may use the same explicit id.
        var id = Guid.NewGuid();
        var services = new ServiceCollection();

        var ex = Record.Exception(() =>
        {
            services.AddSaSchedule("a", b => b.AddJob<Job1>(id));
            services.AddSaSchedule("b", b => b.AddJob<Job2>(id));
        });

        Assert.Null(ex);
    }

    [Fact]
    public void SecondConfiguringCall_RollsBackTheJobsItRegistered()
    {
        // The rejected call must leave the collection exactly as it found it: its core
        // registrations and jobs used to stay behind, so a later job-only call would
        // silently inherit jobs from a call that threw.
        var services = new ServiceCollection();
        services.AddSaSchedule(b => b.FromConfiguration("Schedule"));

        int countAfterFirst = services.Count;

        Assert.Throws<InvalidOperationException>(() =>
            services.AddSaSchedule(b =>
            {
                b.AddJob<Job1>().WithName("Leaked").EveryTime(TimeSpan.FromSeconds(1));
                b.FromConfiguration("Schedule");
            }));

        Assert.Equal(countAfterFirst, services.Count);
    }

    [Fact]
    public void OptionsOnlyFirstCall_TripsTheGuard_ButJobOnlyCallsStayRepeatable()
    {
        // An Options(...) on the builder is what makes a call *configuring*: it creates the
        // marker even without a FromConfiguration, a second such call throws — and job-only
        // calls remain free to contribute jobs to the shared schedule afterwards.
        var services = new ServiceCollection();

        services.AddSaSchedule(b => b.Options(o => o.Configure(_ => { })));

        Assert.Throws<InvalidOperationException>(
            () => services.AddSaSchedule(b => b.Options(o => o.Configure(_ => { }))));

        var exception = Record.Exception(
            () => services.AddSaSchedule(b =>
            {
                b.AddJob<Job1>().WithName("J1").EveryTime(TimeSpan.FromSeconds(1));
            }));

        Assert.Null(exception);

        var job = services.BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>()
            .GetJobSettings()
            .Single();

        Assert.Equal(From.AddSeconds(1), Next(job));
    }

    [Fact]
    public void OptionsCallback_Validate_AddsToTheBuiltInChecks()
    {
        // Validate from Options(...) rides the same pipeline as Configure — a plain
        // IValidateOptions, so a violation surfaces as an OptionsValidationException on the
        // first options read, adding to (not replacing) the built-in checks.
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(
                configure: b => b.Options(o => o.Validate(
                    x => x.Jobs.Count <= 1,
                    "Only one configured job is allowed.")),
                entries: new Dictionary<string, string?>
                {
                    ["Schedule:Jobs:J1:Every"] = "00:00:10",
                    ["Schedule:Jobs:J2:Every"] = "00:00:20",
                })
                .BuildServiceProvider()
                .GetRequiredService<IScheduleSettings>());

        Assert.Contains("Only one configured job is allowed.", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void
        RepeatedCallsWithBuilderButNoOptionsConfiguration_StayRepeatable()
    {
        // The shape downstream libraries use (AddSaPartitional, AddSaOutboxUsingPostgreSql):
        // a configure callback, no options parameters — must not trip the guard.
        // No IConfiguration is registered and no section path is requested, so the options
        // pipeline never pulls one in — and a second such call must not trip the
        // configuring-call guard.
        var services = new ServiceCollection();

        services.AddSaSchedule(b =>
        {
            b.AddJob<Job1>().WithName("J1").EveryTime(TimeSpan.FromSeconds(1));
        });

        services.AddSaSchedule(b =>
        {
            b.AddJob<Job2>().WithName("J2").EveryTime(TimeSpan.FromSeconds(2));
        });

        var settings = services.BuildServiceProvider().GetRequiredService<IScheduleSettings>();

        Assert.Equal(2, settings.GetJobSettings().Count());
    }

    [Fact]
    public void
        BareCallAfterConfiguringCall_DoesNotTripTheGuard()
    {
        // The real downstream shape: the app configures the options (a section here),
        // then a library contributes jobs with a bare AddSaSchedule. The marker is
        // already present — a bare call must not trip it, and the job must still
        // resolve with its code settings.
        var services = NewServices(
            entries: new Dictionary<string, string?>(),
            configSectionPath: "Schedule");

        var exception = Record.Exception(
            () => services.AddSaSchedule(b =>
            {
                b.AddJob<Job2>().WithName("J2").EveryTime(TimeSpan.FromSeconds(7));
            }));

        Assert.Null(exception);

        var job = services.BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>()
            .GetJobSettings()
            .Single();

        Assert.Equal(From.AddSeconds(7), Next(job));
    }

    [Fact]
    public void
        BareCallWithoutConfigurationSection_LeavesCodeSettingsUntouched()
    {
        // No IConfiguration registered at all and no section path — the options pipeline is
        // inert (default options, empty Jobs) and the code settings pass through unchanged.
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>()
                .WithName("J1")
                .EveryTime(TimeSpan.FromSeconds(10))
                .WithInitialDelay(TimeSpan.FromSeconds(99)),
            configSectionPath: null);

        var job = GetJob(settings, "J1");

        Assert.Equal(From.AddSeconds(10), Next(job));
        Assert.Equal(TimeSpan.FromSeconds(99), job.Properties.InitialDelay);
    }

    [Fact]
    public void ImmediateTrue_FromConfig()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1").EveryTime(TimeSpan.FromSeconds(10)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Immediate"] = "true",
            });

        Assert.True(GetJob(settings, "J1").Properties.Immediate);
    }

    [Fact]
    public void ImmediateFalse_RevertsCodeStartImmediate()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>()
                .WithName("J1")
                .StartImmediate()
                .EveryTime(TimeSpan.FromSeconds(10)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:Immediate"] = "false",
            });

        Assert.False(GetJob(settings, "J1").Properties.Immediate);
    }

    [Fact]
    public void IsRunOnceTrue_FromConfig()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1").EveryTime(TimeSpan.FromSeconds(10)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:IsRunOnce"] = "true",
            });

        Assert.True(GetJob(settings, "J1").Properties.IsRunOnce);
    }

    [Fact]
    public void IsRunOnceFalse_RevertsCodeRunOnce()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>()
                .WithName("J1")
                .RunOnce()
                .EveryTime(TimeSpan.FromSeconds(10)),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:IsRunOnce"] = "false",
            });

        Assert.False(GetJob(settings, "J1").Properties.IsRunOnce);
    }

    [Fact]
    public void ConcurrencyOptions_FromConfig_BeatCode()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>()
                .WithName("J1")
                .EveryTime(TimeSpan.FromSeconds(10))
                .WithConcurrencyLimit(1)
                .WithMaxConcurrency(1),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:ConcurrencyLimit"] = "3",
                ["Schedule:Jobs:J1:MaxConcurrency"] = "5",
            });

        var job = GetJob(settings, "J1");

        Assert.Equal(3, job.Properties.ConcurrencyLimit);
        Assert.Equal(5, job.Properties.MaxConcurrency);
    }

    [Fact]
    public void Validator_NegativeConcurrencyLimit_FailsOnResolve()
    {
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:ConcurrencyLimit"] = "-1",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.Contains("must not be negative", ex.Message);
    }

    [Fact]
    public void Validator_ZeroMaxConcurrency_FailsOnResolve()
    {
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:MaxConcurrency"] = "0",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.Contains("at least 1", ex.Message);
    }

    [Fact]
    public void TimeZone_FromJobSection_AppliesToJob()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1").WithCron("0 9 * * *"),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:TimeZone"] = "Europe/Moscow",
            });

        var job = GetJob(settings, "J1");

        Assert.Equal("Europe/Moscow", job.Properties.TimeZone?.Id);

        // The zone must reach the actual timing: the cron adapter now reads the
        // expression on the Moscow wall clock.
        var timing = Assert.IsType<CronTimingAdapter>(job.Properties.Timing);
        Assert.Equal("Europe/Moscow", timing.TimeZone?.Id);
    }

    [Fact]
    public void TimeZone_CodeValue_SurvivesWithoutConfig()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>()
                .WithName("J1")
                .WithCron("0 9 * * *")
                .WithTimeZone("Europe/Moscow"),
            // An empty section: the pipeline binds config only when IConfiguration is
            // registered (NewServices registers it only for a non-null dictionary).
            entries: new Dictionary<string, string?>());

        var job = GetJob(settings, "J1");

        Assert.Equal("Europe/Moscow", job.Properties.TimeZone?.Id);
    }

    [Fact]
    public void ScheduleWideTimeZone_IsTheDefault_JobSectionWins()
    {
        var settings = BuildSettings(
            configure: b =>
            {
                b.AddJob<Job1>().WithName("J1").WithCron("0 9 * * *");
                b.AddJob<Job2>().WithName("J2").WithCron("0 10 * * *");
            },
            entries: new Dictionary<string, string?>
            {
                ["Schedule:TimeZone"] = "Europe/Moscow",
                // J1 has no zone of its own → the schedule default; J2 insists on Berlin.
                ["Schedule:Jobs:J2:TimeZone"] = "Europe/Berlin",
            });

        var j1 = GetJob(settings, "J1");
        var j2 = GetJob(settings, "J2");

        Assert.Equal("Europe/Moscow", j1.Properties.TimeZone?.Id);
        Assert.Equal("Europe/Berlin", j2.Properties.TimeZone?.Id);
    }

    [Fact]
    public void ScheduleWideTimeZone_AppliesEvenWithoutJobSection()
    {
        var settings = BuildSettings(
            configure: b => b.AddJob<Job1>().WithName("J1").WithCron("0 9 * * *"),
            entries: new Dictionary<string, string?>
            {
                ["Schedule:TimeZone"] = "Europe/Moscow",
            });

        var job = GetJob(settings, "J1");

        Assert.Equal("Europe/Moscow", job.Properties.TimeZone?.Id);

        var timing = Assert.IsType<CronTimingAdapter>(job.Properties.Timing);
        Assert.Equal("Europe/Moscow", timing.TimeZone?.Id);
    }

    [Fact]
    public void Validator_InvalidJobTimeZone_FailsOnResolve()
    {
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:Jobs:J1:TimeZone"] = "No/Such_Zone",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.Contains("TimeZone", ex.Message);
        Assert.Contains("not a known", ex.Message);
    }

    [Fact]
    public void Validator_InvalidScheduleWideTimeZone_FailsOnResolve()
    {
        var ex = Assert.Throws<OptionsValidationException>(
            () => NewServices(entries: new Dictionary<string, string?>
            {
                ["Schedule:TimeZone"] = "No/Such_Zone",
            })
            .BuildServiceProvider()
            .GetRequiredService<IScheduleSettings>());

        Assert.Contains("TimeZone", ex.Message);
        Assert.Contains("not a known", ex.Message);
    }
}
