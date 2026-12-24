namespace Sa.Outbox;

/// <summary>Publication destination. Only the storage writer assigns technical publication time.</summary>
public readonly record struct OutboxWriteTarget(int TenantId, string Part);
