namespace Sa.Outbox.PostgreSql.Tracking;

/// <summary>Manual replay counts per eligible predecessor. Repeated calls create independent tasks.</summary>
/// <param name="Created">New Pending tasks.</param>
/// <param name="MessageExpired">Originals absent from active storage.</param>
public readonly record struct PgRequeueResult(int Created, int MessageExpired);
