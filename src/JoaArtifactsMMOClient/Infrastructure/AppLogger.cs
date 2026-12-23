namespace JoaArtifactsMMOClient.Infrastructure;

public static class AppLogger
{
    // public T ILogger<T> CreateLogger()

    private static ILogger? _logger;

    public static ILogger GetLogger()
    {
        if (_logger is null)
        {
            _logger = LoggerFactory.Create(options).CreateLogger("AppLogger");
        }

        return _logger;
    }

    public static bool DisableLogging { get; set; } = false;

    public static readonly Action<ILoggingBuilder> options = builder =>
    {
        if (DisableLogging)
        {
            return;
        }

        builder.AddSimpleConsole(options =>
        {
            options.IncludeScopes = true;
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });
    };
    public static ILoggerFactory loggerFactory { get; } = LoggerFactory.Create(options);
}
