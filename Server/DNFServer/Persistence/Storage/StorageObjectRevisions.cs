using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal static class MySqlObjectRevisions
{
	public static async Task<ulong> GetAsync(
		MySqlConnectionFactory factory, string objectKind, string objectKey,
		CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		objectKind = MySqlStorageValidation.AsciiToken(objectKind, nameof(objectKind), 128);
		objectKey = MySqlStorageValidation.Utf8Key(objectKey, nameof(objectKey), 191);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		await using var command = new MySqlCommand(
			"SELECT `revision` FROM `s9_object_revisions` WHERE `object_kind` = @kind AND `object_key` = @key",
			connection);
		command.Parameters.AddWithValue("@kind", objectKind);
		command.Parameters.AddWithValue("@key", objectKey);
		object value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value == null || value == DBNull.Value
			? 0
			: Convert.ToUInt64(value, CultureInfo.InvariantCulture);
	}

	public static async Task<bool> CompareAndSwapAsync(
		MySqlUnitOfWork unitOfWork, string objectKind, string objectKey, ulong expectedRevision,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		objectKind = MySqlStorageValidation.AsciiToken(objectKind, nameof(objectKind), 128);
		objectKey = MySqlStorageValidation.Utf8Key(objectKey, nameof(objectKey), 191);
		if (expectedRevision == 0)
		{
			await using MySqlCommand insert = unitOfWork.CreateCommand(
				"INSERT IGNORE INTO `s9_object_revisions` "
				+ "(`object_kind`, `object_key`, `revision`, `updated_at_utc`) "
				+ "VALUES (@kind, @key, 1, UTC_TIMESTAMP(6))");
			insert.Parameters.AddWithValue("@kind", objectKind);
			insert.Parameters.AddWithValue("@key", objectKey);
			return await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
		}
		await using MySqlCommand update = unitOfWork.CreateCommand(
			"UPDATE `s9_object_revisions` SET `revision` = `revision` + 1, "
			+ "`updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `object_kind` = @kind AND `object_key` = @key AND `revision` = @expected");
		update.Parameters.AddWithValue("@kind", objectKind);
		update.Parameters.AddWithValue("@key", objectKey);
		update.Parameters.AddWithValue("@expected", expectedRevision);
		return await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
	}
}
