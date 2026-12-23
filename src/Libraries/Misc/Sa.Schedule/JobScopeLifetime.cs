namespace Sa.Schedule;

/// <summary>Controls how long a slot keeps its job, interceptors and scoped services.</summary>
public enum JobScopeLifetime
{
    /// <summary>Reuse the scope until this slot stops. This is the default.</summary>
    PerRun,

    /// <summary>Open a fresh scope for each execution and release it after error handling.</summary>
    PerIteration
}
