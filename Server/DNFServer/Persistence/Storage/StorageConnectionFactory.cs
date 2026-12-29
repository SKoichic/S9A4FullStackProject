using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed class MySqlConnectionFactory
{
	public const string ConnectionEnvironment = "DNF_MYSQL_CONNECTION";
	public const string TestConnectionEnvironment = "DNF_MYSQL_TEST_CONNECTION";

	private readonly string _connectionString;

	public string DatabaseName { get; }

	private MySqlConnectionFactory(string connectionString, string databaseName)
	{
		_connectionString = connectionString;
		DatabaseName = databaseName;
	}

	public static MySqlConnectionFactory Create(string connectionString)
	{
		if (string.IsNullOrWhiteSpace(connectionString))
			throw new ArgumentException("A MySQL connection string is required.", nameof(connectionString));
		MySqlConnectionStringBuilder builder;
		try
		{
			builder = new MySqlConnectionStringBuilder(connectionString);
		}
		catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
		{
			throw new MySqlStorageException("MySQL connection settings are invalid.", ex);
		}
		if (string.IsNullOrWhiteSpace(builder.Database))
			throw new MySqlStorageException("MySQL connection settings must name an existing database; the storage layer never creates one.");
		builder.UseAffectedRows = true;
		return new MySqlConnectionFactory(builder.ConnectionString, builder.Database);
	}

	public async Task<MySqlConnection> OpenAsync(CancellationToken cancellationToken = default)
	{
		var connection = new MySqlConnection(_connectionString);
		try
		{
			await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
			return connection;
		}
		catch
		{
			await connection.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	internal static MySqlConnectionStringBuilder CreateAdminBuilder(string connectionString)
	{
		if (string.IsNullOrWhiteSpace(connectionString))
			throw new ArgumentException("A MySQL test connection string is required.", nameof(connectionString));
		MySqlConnectionStringBuilder builder;
		try
		{
			builder = new MySqlConnectionStringBuilder(connectionString);
		}
		catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
		{
			throw new MySqlStorageException("MySQL test connection settings are invalid.", ex);
		}
		builder.Database = "";
		builder.UseAffectedRows = true;
		return builder;
	}
}

internal static class MySqlServerVersion
{
	public const string RequiredSeries = "8.4";

	public static async Task RequireAsync(MySqlConnection connection, CancellationToken cancellationToken = default)
	{
		await using var command = new MySqlCommand("SELECT VERSION()", connection);
		object versionValue = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		string version = Convert.ToString(versionValue, CultureInfo.InvariantCulture) ?? "";
		Match match = Regex.Match(version, @"^(\d+)\.(\d+)", RegexOptions.CultureInvariant);
		if (!match.Success
			|| !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int major)
			|| !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minor)
			|| major != 8 || minor != 4)
			throw new MySqlUnsupportedServerException(version);
	}
}
