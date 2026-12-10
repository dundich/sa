using System.Diagnostics;

namespace Sa.Outbox.Telemetry;

/// <summary>
/// The outbox's <see cref="ActivitySource"/>: one publish span per publish call, one storage span per
/// bulk write, and — through <see cref="StartConsume{TMessage}(IOutboxContext{TMessage})"/> — a
/// consumer span per message, in the trace the message was published in.
/// </summary>
/// <remarks>
/// <para>
/// Registered as a singleton by <c>AddSaOutbox</c>; configure the names with
/// <see cref="OutboxTelemetryExtensions.AddOutboxTelemetry"/>. Without a listener on
/// <see cref="OutboxTelemetryNames.SourceName"/> every start method returns <see langword="null"/>
/// and the delivery and publish paths run exactly as before.
/// </para>
/// <para>
/// The consumer span is <b>not</b> started by the library: a consumer receives a batch and decides
/// how to walk it, so wrapping it per message would either hide the loop or create one span for
/// messages that belong to different traces. Call
/// <see cref="StartConsume{TMessage}(IOutboxContext{TMessage})"/> inside the loop instead; the span
/// continues the publish trace through <see cref="IOutboxContext.TraceId"/>.
/// </para>
/// </remarks>
public sealed class OutboxTelemetry : IDisposable
{
    private readonly ActivitySource _source;

    internal OutboxTelemetry(OutboxTelemetryOptions? options = null)
    {
        options ??= new OutboxTelemetryOptions();
        options.Validate();

        Options = options;

        // Composed once: the names are stable for the process, and resolving the entry assembly on
        // every span would put reflection in the publish hot path.
        Names = OutboxTelemetryNames.Resolve(options);

        _source = new ActivitySource(
            Names.SourceName,
            typeof(OutboxTelemetry).Assembly.GetName().Version?.ToString() ?? "0.0.0");
    }

    /// <summary>
    /// The settings this instance was created with.
    /// </summary>
    public OutboxTelemetryOptions Options { get; }

    /// <summary>
    /// The names this instance emits under, with every unset name derived from the runtime
    /// application name. <see cref="OutboxTelemetryNames.SourceName"/> is the one to register with
    /// the tracer provider.
    /// </summary>
    public OutboxTelemetryNames Names { get; }

    /// <summary>The activity source the tracer provider listens on.</summary>
    public ActivitySource Source => _source;

    /// <summary>
    /// Starts the span covering one publish call.
    /// </summary>
    /// <param name="partName">The part the messages are published to.</param>
    /// <param name="tenantId">The tenant of the messages.</param>
    /// <param name="batchSize">The number of messages in the call.</param>
    /// <returns>The span, or <see langword="null"/> when telemetry is disabled or not sampled.</returns>
    internal Activity? StartPublish(string partName, int tenantId, int batchSize)
    {
        Activity? activity = Start(Names.PublishSpanName, ActivityKind.Producer);
        if (activity is null) return null;

        activity.SetTag(OutboxTelemetryTags.MessagingSystem, OutboxTelemetryTags.SystemValue);
        activity.SetTag(OutboxTelemetryTags.MessagingOperation, OutboxTelemetryTags.PublishOperation);
        activity.SetTag(OutboxTelemetryTags.OutboxPart, partName);
        activity.SetTag(OutboxTelemetryTags.OutboxTenantId, tenantId);
        activity.SetTag(OutboxTelemetryTags.MessagingBatchMessageCount, batchSize);

        return activity;
    }

    /// <summary>
    /// Starts the storage span covering one bulk write, below the current activity.
    /// </summary>
    /// <param name="providerName">The provider that performs the write.</param>
    /// <param name="count">The number of messages in the chunk.</param>
    /// <returns>The span, or <see langword="null"/> when telemetry is disabled or not sampled.</returns>
    internal Activity? StartStore(string providerName, int count)
    {
        Activity? activity = Start(Names.StoreSpanName, ActivityKind.Client);
        if (activity is null) return null;

        activity.SetTag(OutboxTelemetryTags.OutboxOperation, OutboxTelemetryTags.InsertOperation);
        activity.SetTag(OutboxTelemetryTags.OutboxProvider, providerName);
        activity.SetTag(OutboxTelemetryTags.MessagingBatchMessageCount, count);

        return activity;
    }

    /// <summary>
    /// Starts the consumer span for one message, continuing the trace the message was published in.
    /// </summary>
    /// <typeparam name="TMessage">The message type, recorded as a span attribute.</typeparam>
    /// <param name="context">The message context handed to the consumer.</param>
    /// <returns>The span, or <see langword="null"/> when telemetry is disabled or not sampled.</returns>
    /// <remarks>
    /// The parent is a placeholder span id: the outbox stores the trace id of a message but not the
    /// span id that published it. The trace id therefore matches the publish trace, while the exact
    /// span-to-span link is unavailable unless the payload carries the full <c>traceparent</c>.
    /// </remarks>
    public Activity? StartConsume<TMessage>(IOutboxContext<TMessage> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return StartConsumeCore(context, typeof(TMessage).FullName ?? typeof(TMessage).Name);
    }

    /// <summary>
    /// Starts the consumer span for one message, continuing the trace the message was published in.
    /// </summary>
    /// <param name="context">The message context handed to the consumer.</param>
    /// <returns>The span, or <see langword="null"/> when telemetry is disabled or not sampled.</returns>
    public Activity? StartConsume(IOutboxContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return StartConsumeCore(context, payloadType: null);
    }

    /// <summary>
    /// Resolves the trace id the current activity carries, falling back to
    /// <see cref="Activity.Current"/> when the outbox emitted no span of its own.
    /// </summary>
    /// <param name="activity">The span started by the outbox, if any.</param>
    /// <returns>The W3C trace id, or <see cref="Guid.Empty"/> when there is no ambient W3C activity.</returns>
    internal static Guid ResolveAmbientTraceId(Activity? activity)
        => activity is not null
            ? OutboxTraceIds.ToGuid(activity.TraceId)
            : OutboxTraceIds.FromActivity(Activity.Current);

    private Activity? StartConsumeCore(IOutboxContext context, string? payloadType)
    {
        Guid traceId = context.TraceId;

        Activity? activity = traceId == Guid.Empty
            ? Start(Names.MessageSpanName, ActivityKind.Consumer)
            : Start(Names.MessageSpanName, ActivityKind.Consumer, OutboxTraceIds.ToParentContext(traceId));

        if (activity is null) return null;

        activity.SetTag(OutboxTelemetryTags.MessagingSystem, OutboxTelemetryTags.SystemValue);
        activity.SetTag(OutboxTelemetryTags.MessagingOperation, "receive");
        activity.SetTag(OutboxTelemetryTags.MessagingMessageId, context.PayloadId);
        activity.SetTag(OutboxTelemetryTags.OutboxPart, context.PartInfo.Part);
        activity.SetTag(OutboxTelemetryTags.OutboxTenantId, context.PartInfo.TenantId);
        activity.SetTag(OutboxTelemetryTags.OutboxAttempt, context.DeliveryInfo.Attempt);

        if (payloadType is not null)
            activity.SetTag(OutboxTelemetryTags.MessagingMessageType, payloadType);

        if (traceId != Guid.Empty)
            activity.SetTag(OutboxTelemetryTags.OutboxTraceId, OutboxTraceIds.ToHex(traceId));

        return activity;
    }

    private Activity? Start(string name, ActivityKind kind)
        => Options.Enabled ? _source.StartActivity(name, kind) : null;

    private Activity? Start(string name, ActivityKind kind, ActivityContext parent)
        => Options.Enabled ? _source.StartActivity(name, kind, parent) : null;

    /// <summary>Disposes the activity source.</summary>
    public void Dispose() => _source.Dispose();
}
