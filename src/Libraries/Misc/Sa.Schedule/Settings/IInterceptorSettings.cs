namespace Sa.Schedule.Settings;

internal interface IInterceptorSettings
{
    IReadOnlyList<JobInterceptorSettings> Interceptors { get; }
}
