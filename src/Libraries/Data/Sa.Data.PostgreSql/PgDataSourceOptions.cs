namespace Sa.Data.PostgreSql;

/// <summary>
/// Настройки PostgreSQL data source, обслуживаемые стандартным конвейером
/// <c>Microsoft.Extensions.Options</c>: <c>Configure</c> → <c>PostConfigure</c> (нормализация) →
/// валидация.
/// </summary>
/// <remarks>
/// Один плоский тип, как у <c>Sa.HybridFileStorage.FileSystem</c> / <c>Sa.Data.S3</c>, — отдельной
/// «настроечной» копии нет. <see cref="PgDataSource"/> собирается прямо из этого экземпляра.
/// <para>
/// Основная настройка — <see cref="ConnectionString"/>: пулинг, таймауты и <c>Search Path</c>
/// задаются внутри самой строки. Если строка пуста, data source строится из уже зарегистрированного в
/// DI <see cref="Npgsql.NpgsqlDataSource"/> — то есть переиспользует его pool, а не создаёт второй.
/// </para>
/// <para>
/// <see cref="ApplicationName"/> и <see cref="CommandTimeout"/> — отдельные свойства поверх строки:
/// имя приложения и таймаут команды можно задать из конфигурации рядом со строкой, и они перекроют
/// одноимённые ключи в ней.
/// </para>
/// </remarks>
public class PgDataSourceOptions
{
    /// <summary>
    /// Строка подключения PostgreSQL. Пустая строка — фолбэк на зарегистрированный
    /// <see cref="Npgsql.NpgsqlDataSource"/>.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Значение <c>application_name</c>, под которым приложение видно в <c>pg_stat_activity</c>,
    /// в <c>current_setting('application_name')</c> и в логах сервера.
    /// </summary>
    /// <remarks>
    /// <c>null</c> или пусто — строка подключения не переписывается, и действует значение
    /// ключа <c>Application Name</c>, если он в ней есть (иначе дефолт Npgsql). Непустое значение
    /// перекрывает ключ в строке, остальные параметры соединения сохраняются.
    /// <para>
    /// Не применяется, когда <see cref="ConnectionString"/> пуст и data source заимствует
    /// зарегистрированный <see cref="Npgsql.NpgsqlDataSource"/>: пул принадлежит его регистрации,
    /// поэтому имя задаётся там — например,
    /// <c>AddNpgsqlDataSource(cs, b =&gt; b.ConnectionStringBuilder.ApplicationName = "…")</c>.
    /// </para>
    /// </remarks>
    public string? ApplicationName { get; set; }

    /// <summary>
    /// Таймаут выполнения одной команды в секундах — значение ключа <c>Command Timeout</c>.
    /// <c>null</c> — ключ в строке не переписывается (действует значение из неё, иначе дефолт
    /// Npgsql — 30 секунд). <c>0</c> — без ограничения.
    /// </summary>
    /// <remarks>
    /// Таймаут установки соединения и ожидания свободного соединения в пуле — это другой ключ,
    /// <c>Timeout</c> (15 секунд по умолчанию); он остаётся в строке подключения.
    /// Как и <see cref="ApplicationName"/>, не применяется к заимствованному
    /// <see cref="Npgsql.NpgsqlDataSource"/>: там таймаут задаётся на его регистрации.
    /// </remarks>
    public int? CommandTimeout { get; set; }

    /// <summary>
    /// Приводит значение к каноническому виду. Конвейер вызывает это до валидации, поэтому
    /// <see cref="PgDataSourceOptionsValidator"/> и фабрика видят уже обрезанную строку.
    /// </summary>
    public virtual void Normalize()
    {
        ConnectionString = ConnectionString?.Trim() ?? string.Empty;
        ApplicationName = string.IsNullOrWhiteSpace(ApplicationName) ? null : ApplicationName.Trim();
    }
}
