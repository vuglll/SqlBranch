using System.Globalization;
using Microsoft.Data.SqlClient;

namespace SqlBranch.Core.Engine;

/// <summary>Where the engine listens on the container host.</summary>
public sealed record EngineEndpoint(string Host, int Port)
{
    /// <summary>The engine's published port on the loopback address.</summary>
    public static EngineEndpoint Loopback(int port) => new("127.0.0.1", port);
}

/// <summary>One open connection to the engine. The only way Core runs SQL.</summary>
public interface IEngineSession : IAsyncDisposable
{
    /// <summary>Runs a query and returns its first column of its first row.</summary>
    Task<object?> ScalarAsync(string sql, CancellationToken cancellationToken);

    /// <summary>Runs a query with named parameters (<c>@name</c>, keys without the at sign) and returns its first column of its first row.</summary>
    Task<object?> ScalarAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken);

    /// <summary>Runs a statement that returns no rows.</summary>
    Task ExecuteAsync(string sql, CancellationToken cancellationToken);

    /// <summary>Runs a query and returns every row of its first result set.</summary>
    Task<IReadOnlyList<object?[]>> QueryAsync(string sql, CancellationToken cancellationToken);

    /// <summary>
    /// Runs a query with named parameters and returns every row of its first result set as column name
    /// to value (names compare without regard to case). A SQL Server error is thrown as <see cref="EngineSqlException"/>.
    /// </summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryRowsAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken);

    /// <summary>
    /// Runs a statement with named parameters and no time limit, for work that takes as long as the data is big,
    /// such as <c>RESTORE DATABASE</c>. A SQL Server error is thrown as <see cref="EngineSqlException"/>.
    /// </summary>
    Task ExecuteAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken);
}

/// <summary>A SQL Server error, with the numbers of the errors the server reported.</summary>
public sealed class EngineSqlException : Exception
{
    public EngineSqlException()
        : this(string.Empty, [])
    {
    }

    public EngineSqlException(string message)
        : this(message, [])
    {
    }

    public EngineSqlException(string message, Exception innerException)
        : base(message, innerException)
    {
        Numbers = [];
    }

    public EngineSqlException(string message, IReadOnlyList<int> numbers)
        : this(message, numbers, 0)
    {
    }

    public EngineSqlException(string message, IReadOnlyList<int> numbers, int severity)
        : base(message)
    {
        Numbers = numbers;
        Severity = severity;
    }

    /// <summary>The severity class of the error (0 when unknown). Class 20 and above closes the connection.</summary>
    public int Severity { get; }

    private static readonly int[] UnknownOutcomeNumbers = [-2, 0, -1, 64, 233, 10053, 10054];

    /// <summary>
    /// True when the error does not prove the statement was refused: a timeout, a cancel or a broken connection.
    /// A statement that failed this way may still have run on the server.
    /// </summary>
    public bool OutcomeUnknown => Severity >= 20 || Numbers.Any(UnknownOutcomeNumbers.Contains) || Numbers.Count == 0;

    /// <summary>Wraps a SqlClient error, keeping every error number and the severity class.</summary>
    public static EngineSqlException From(SqlException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new EngineSqlException(error.Message, [.. error.Errors.Cast<SqlError>().Select(e => e.Number)], error.Class);
    }

    /// <summary>The error numbers in the order the server sent them.</summary>
    public IReadOnlyList<int> Numbers { get; }

    /// <summary>True when the server reported the error number.</summary>
    public bool Has(int number) => Numbers.Contains(number);
}

/// <summary>Which session of the engine a pause session is. SQL Server uses session ids again, so the login time goes with it.</summary>
public sealed record PauseSessionId(int SessionId, string LoginTime);

/// <summary>
/// The session that pauses the writes of a database for a snapshot (design D2). It is used for one batch only, which
/// ends the session itself. The batch has no time limit and cannot be cancelled: a cancel would stop the batch and
/// leave the session open with the pause.
/// </summary>
public interface IEnginePauseSession : IAsyncDisposable
{
    /// <summary>Reads the id and login time of this session.</summary>
    Task<PauseSessionId> IdentifyAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Runs the batch and waits until it ends. Returns the message of the <c>RAISERROR</c> of severity 20 or above that
    /// ended the session, or null when the session ended without one: the connection was lost, the session was killed,
    /// or the batch returned. A SQL Server error that left the session open is thrown as <see cref="EngineSqlException"/>.
    /// </summary>
    Task<string?> RunToEndAsync(string sql);
}

/// <summary>Opens sessions as <c>sa</c>. Unit tests use a fake; the real one is <see cref="SqlClientEngineConnector"/>.</summary>
public interface IEngineConnector
{
    /// <summary>Opens a session or throws when the engine does not accept the login.</summary>
    Task<IEngineSession> ConnectAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken);

    Task<IEngineSession> ConnectLoginAsync(EngineEndpoint endpoint, string login, string password, string database, CancellationToken cancellationToken);

    /// <summary>Opens a session whose connection cannot be replaced while it owns locks or other session state.</summary>
    internal Task<IEngineSession> ConnectKeptAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
        ConnectAsync(endpoint, password, cancellationToken);

    internal Task<IEngineSession> ConnectKeptLoginAsync(EngineEndpoint endpoint, string login, string password, string database, CancellationToken cancellationToken) =>
        ConnectLoginAsync(endpoint, login, password, database, cancellationToken);

    /// <summary>Opens a pause session in <c>master</c>: not pooled, and never reconnected behind the caller's back.</summary>
    Task<IEnginePauseSession> ConnectPauseAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken);
}

/// <summary>The connector over Microsoft.Data.SqlClient. The password goes into the connection, never onto a command line.</summary>
public sealed class SqlClientEngineConnector : IEngineConnector
{
    public const int ConnectTimeoutSeconds = 5;

    public Task<IEngineSession> ConnectAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
        ConnectLoginAsync(endpoint, "sa", password, "master", cancellationToken);

    public Task<IEngineSession> ConnectLoginAsync(EngineEndpoint endpoint, string login, string password, string database, CancellationToken cancellationToken) =>
        OpenSessionAsync(ConnectionSettings(endpoint, login, password, database, keepSession: false), cancellationToken);

    Task<IEngineSession> IEngineConnector.ConnectKeptAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
        OpenSessionAsync(ConnectionSettings(endpoint, "sa", password, "master", keepSession: true), cancellationToken);

    Task<IEngineSession> IEngineConnector.ConnectKeptLoginAsync(
        EngineEndpoint endpoint, string login, string password, string database, CancellationToken cancellationToken) =>
        OpenSessionAsync(ConnectionSettings(endpoint, login, password, database, keepSession: true), cancellationToken);

    public async Task<IEnginePauseSession> ConnectPauseAsync(EngineEndpoint endpoint, string password, CancellationToken cancellationToken) =>
        new PauseSession(await OpenAsync(PauseConnectionString(endpoint, password), cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// The connection of a pause session. It is not pooled, so disposing it ends the engine session and with it the
    /// pause, and it never reconnects: a new connection would be a session that holds no pause.
    /// </summary>
    internal static string PauseConnectionString(EngineEndpoint endpoint, string password) =>
        ConnectionSettings(endpoint, "sa", password, "master", keepSession: true).ConnectionString;

    /// <summary>The command of the pause batch: no time limit, the engine ends it.</summary>
    internal static SqlCommand PauseCommand(string sql, SqlConnection? connection) => new(sql, connection) { CommandTimeout = 0 };

    /// <summary>The message of the <c>RAISERROR</c> (error 50000) of severity 20 or above, which is how the pause batch answers.</summary>
    internal static string? EndingMessage(IEnumerable<(int Number, byte Class, string Message)> errors) =>
        errors.Where(e => e.Number == 50000 && e.Class >= 20).Select(e => e.Message).FirstOrDefault();

    internal static SqlConnectionStringBuilder ConnectionSettings(EngineEndpoint endpoint, string login, string password, string database, bool keepSession)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = string.Create(CultureInfo.InvariantCulture, $"{endpoint.Host},{endpoint.Port}"),
            UserID = login,
            InitialCatalog = database,
            Password = password,
            TrustServerCertificate = true,
            Pooling = false,
            ConnectTimeout = ConnectTimeoutSeconds,
            ApplicationName = "sqlbranch",
        };

        if (keepSession)
        {
            // A recovered connection would have none of the old session's locks or single-user access.
            builder.ConnectRetryCount = 0;
        }

        return builder;
    }

    private static async Task<IEngineSession> OpenSessionAsync(SqlConnectionStringBuilder settings, CancellationToken cancellationToken) =>
        new Session(await OpenAsync(settings.ConnectionString, cancellationToken).ConfigureAwait(false));

    private static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return connection;
    }

    private sealed class PauseSession(SqlConnection connection) : IEnginePauseSession
    {
        public async Task<PauseSessionId> IdentifyAsync(CancellationToken cancellationToken)
        {
            try
            {
                await using var command = new SqlCommand(
                    "SELECT session_id, CONVERT(varchar(27), login_time, 121) FROM sys.dm_exec_sessions WHERE session_id = @@SPID;", connection);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                return new PauseSessionId(reader.GetInt16(0), reader.GetString(1));
            }
            catch (SqlException ex)
            {
                throw EngineSqlException.From(ex);
            }
        }

        public async Task<string?> RunToEndAsync(string sql)
        {
            try
            {
                await using var command = PauseCommand(sql, connection);
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            catch (SqlException ex)
            {
                if (EndingMessage(ex.Errors.Cast<SqlError>().Select(e => (e.Number, e.Class, e.Message))) is { } message)
                {
                    return message;
                }

                if (ex.Class >= 20)
                {
                    return null;
                }

                throw EngineSqlException.From(ex);
            }
        }

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class Session(SqlConnection connection) : IEngineSession
    {
        public async Task<object?> ScalarAsync(string sql, CancellationToken cancellationToken)
        {
            await using var command = Command(sql);
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is DBNull ? null : value;
        }

        public async Task<object?> ScalarAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            await using var command = Command(sql);
            foreach (var (name, value) in parameters)
            {
                command.Parameters.Add(new SqlParameter(name, value ?? DBNull.Value));
            }

            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return result is DBNull ? null : result;
        }

        public async Task ExecuteAsync(string sql, CancellationToken cancellationToken)
        {
            try
            {
                await using var command = Command(sql);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqlException ex)
            {
                // Wrapped like the parameterized overload, so a caller can tell a server refusal from a lost connection.
                throw EngineSqlException.From(ex);
            }
        }

        public async Task<IReadOnlyList<object?[]>> QueryAsync(string sql, CancellationToken cancellationToken)
        {
            await using var command = Command(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var rows = new List<object?[]>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                rows.Add(row);
            }

            return rows;
        }

        public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryRowsAsync(
            string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            try
            {
                await using var command = Command(sql, parameters);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var rows = new List<IReadOnlyDictionary<string, object?>>();
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }

                    rows.Add(row);
                }

                return rows;
            }
            catch (SqlException ex)
            {
                throw Wrap(ex);
            }
        }

        public async Task ExecuteAsync(string sql, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            try
            {
                await using var command = Command(sql, parameters);
                command.CommandTimeout = 0;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqlException ex)
            {
                throw Wrap(ex);
            }
        }

        public ValueTask DisposeAsync() => connection.DisposeAsync();

        private static EngineSqlException Wrap(SqlException ex) => EngineSqlException.From(ex);

        private SqlCommand Command(string sql, IReadOnlyDictionary<string, object?> parameters)
        {
            var command = Command(sql);
            foreach (var (name, value) in parameters)
            {
                command.Parameters.Add(new SqlParameter(name, value ?? DBNull.Value));
            }

            return command;
        }

        private SqlCommand Command(string sql) => new(sql, connection) { CommandTimeout = 120 };
    }
}
