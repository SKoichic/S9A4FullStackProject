using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlAccount(
	string AccountId, DateTime CreatedAtUtc, DateTime UpdatedAtUtc, string PasswordHash, string Status, ulong Revision);

internal sealed record MySqlCloudIdentity(
	string Provider, string Subject, string AccountId, DateTime LinkedAtUtc, ulong Revision);

internal sealed record MySqlAccountBan(
	ulong BanId, string AccountId, string Reason, string Source,
	DateTime StartsAtUtc, DateTime? ExpiresAtUtc, DateTime CreatedAtUtc, DateTime? RevokedAtUtc);

internal sealed record MySqlCloudAccountProvisionResult(
	MySqlAccount Account, MySqlCloudIdentity Identity, bool Created);

internal sealed record MySqlLoginDecision(
	bool Allowed, string Code, MySqlAccount Account, MySqlCloudIdentity Identity, MySqlAccountBan ActiveBan);

internal static class MySqlIdentityRules
{
	public const int DefaultBaseSlots = 50;
	public const int MaxSlots = 100;
	public const int MaxExtraSlots = 68;
	public const int FormerNameRetentionDays = 180;
	public const int CharacterNameBytes = 12;
	public const string CharacterSequenceScope = "b1";
	public const string CharacterSequenceName = "character_id";
	public const long MaxCharacterId = 65535;

	private const string PasswordPrefix = "pbkdf2-sha256";
	private const int PasswordIterations = 100000;
	private const int PasswordSaltBytes = 16;
	private const int PasswordHashBytes = 32;
	private static readonly Encoding NameEncoding = CreateNameEncoding();

	private static Encoding CreateNameEncoding()
	{
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		return Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
	}

	public static string AccountId(string accountId)
	{
		if (string.IsNullOrEmpty(accountId) || accountId.Length > 190
			|| accountId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
			throw new ArgumentException("accountId must contain 1-190 non-control characters without whitespace.", nameof(accountId));
		return accountId;
	}

	public static string Provider(string provider)
	{
		if (string.IsNullOrEmpty(provider) || provider.Length > 32 || provider.Any(c => c < 'a' || c > 'z'))
			throw new ArgumentException("provider must contain 1-32 lowercase ASCII letters.", nameof(provider));
		return provider;
	}

	public static string Subject(string subject)
	{
		if (string.IsNullOrEmpty(subject) || subject.Length > 190 || subject.Any(char.IsControl))
			throw new ArgumentException("subject must contain 1-190 characters without control characters.", nameof(subject));
		return subject;
	}

	public static int BaseSlots(int baseSlots)
	{
		if (baseSlots < 1 || baseSlots > DefaultBaseSlots)
			throw new ArgumentOutOfRangeException(nameof(baseSlots), "baseSlots must be 1-" + DefaultBaseSlots + ".");
		return baseSlots;
	}

	public static int ExtraSlots(int baseSlots, int extraSlots)
	{
		BaseSlots(baseSlots);
		int upper = Math.Min(MaxExtraSlots, MaxSlots - baseSlots);
		if (extraSlots < 0 || extraSlots > upper)
			throw new ArgumentOutOfRangeException(nameof(extraSlots), "extraSlots must be 0-" + upper + ".");
		return extraSlots;
	}

	public static string BanReason(string reason)
	{
		if (string.IsNullOrWhiteSpace(reason) || reason.Length > 255 || reason.Any(char.IsControl))
			throw new ArgumentException("reason must contain 1-255 non-control characters.", nameof(reason));
		return reason;
	}

	public static string BanSource(string source)
	{
		if (string.IsNullOrEmpty(source) || source.Length > 64
			|| source.Any(c => c < '!' || c > '~'))
			throw new ArgumentException("source must contain 1-64 printable ASCII characters.", nameof(source));
		return source;
	}

	public static string Password(string password)
	{
		if (password == null)
			throw new ArgumentNullException(nameof(password));
		if (password.Length > 1024)
			throw new ArgumentException("password must be at most 1024 characters.", nameof(password));
		return password;
	}

	public static string HashPassword(string password)
	{
		password = Password(password);
		byte[] salt = RandomNumberGenerator.GetBytes(PasswordSaltBytes);
		byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
			password, salt, PasswordIterations, HashAlgorithmName.SHA256, PasswordHashBytes);
		return PasswordPrefix + "$" + PasswordIterations.ToString(CultureInfo.InvariantCulture)
			+ "$" + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(hash);
	}

	public static bool VerifyPassword(string password, string stored)
	{
		if (password == null || string.IsNullOrEmpty(stored))
			return false;
		try
		{
			string[] parts = stored.Split('$');
			if (parts.Length != 4 || parts[0] != PasswordPrefix
				|| !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int iterations)
				|| iterations != PasswordIterations)
				return false;
			byte[] salt = Convert.FromBase64String(parts[2]);
			byte[] expected = Convert.FromBase64String(parts[3]);
			if (salt.Length != PasswordSaltBytes || expected.Length != PasswordHashBytes)
				return false;
			byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
				password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
			return CryptographicOperations.FixedTimeEquals(actual, expected);
		}
		catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException)
		{
			return false;
		}
	}

	public static bool TryNormalizeCharacterName(string name, out string normalized, out string key)
	{
		normalized = null;
		key = null;
		if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
			return false;
		byte[] encoded;
		string decoded;
		try
		{
			encoded = NameEncoding.GetBytes(name);
			if (encoded.Length < 1 || encoded.Length > CharacterNameBytes)
				return false;
			decoded = NameEncoding.GetString(encoded);
		}
		catch (EncoderFallbackException)
		{
			return false;
		}
		catch (DecoderFallbackException)
		{
			return false;
		}
		if (!string.Equals(decoded, name, StringComparison.Ordinal))
			return false;
		normalized = name;
		key = ComputeNameKey(name);
		return true;
	}

	public static string NormalizeCharacterName(string name)
	{
		if (!TryNormalizeCharacterName(name, out string normalized, out _))
			throw new ArgumentException("name must be 1-12 GB18030 bytes, non-control, non-whitespace and round-trip exactly.", nameof(name));
		return normalized;
	}

	public static string ComputeNameKey(string name)
	{
		return Convert.ToHexString(Encoding.UTF8.GetBytes(name.ToUpperInvariant())).ToLowerInvariant();
	}

	public static string CharacterNameKey(string name)
	{
		return ComputeNameKey(NormalizeCharacterName(name));
	}
}

internal static class MySqlIdentityRepository
{
	private const string AccountSelect =
		"SELECT `account_id`, `created_at_utc`, `updated_at_utc`, `password_hash`, `status`, `revision` FROM `s9_accounts`";
	private const string IdentitySelect =
		"SELECT `provider`, `subject`, `account_id`, `linked_at_utc`, `revision` FROM `s9_cloud_identities`";
	private const string BanSelect =
		"SELECT `ban_id`, `account_id`, `reason`, `source`, `starts_at_utc`, `expires_at_utc`, `created_at_utc`, `revoked_at_utc` FROM `s9_account_bans`";

	public static async Task<MySqlAccount> FindAccountAsync(
		MySqlConnectionFactory factory, string accountId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(AccountSelect + " WHERE `account_id` = @account", connection);
		command.Parameters.AddWithValue("@account", accountId);
		return await ReadAccountAsync(command, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlAccount> GetAccountAsync(
		MySqlConnectionFactory factory, string accountId, CancellationToken cancellationToken = default)
	{
		MySqlAccount account = await FindAccountAsync(factory, accountId, cancellationToken).ConfigureAwait(false);
		if (account == null)
			throw IdentityError("account_not_found", "Account does not exist.");
		return account;
	}

	public static async Task<MySqlCloudIdentity> FindCloudIdentityAsync(
		MySqlConnectionFactory factory, string provider, string subject, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		provider = MySqlIdentityRules.Provider(provider);
		subject = MySqlIdentityRules.Subject(subject);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(
			IdentitySelect + " WHERE `provider` = @provider AND `subject` = @subject", connection);
		command.Parameters.AddWithValue("@provider", provider);
		command.Parameters.AddWithValue("@subject", subject);
		return await ReadIdentityAsync(command, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlAccount> CreateLocalAccountAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string password, int baseSlots = MySqlIdentityRules.DefaultBaseSlots,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		baseSlots = MySqlIdentityRules.BaseSlots(baseSlots);
		string passwordHash = MySqlIdentityRules.HashPassword(password);
		await InsertAccountAsync(unitOfWork, accountId, passwordHash, baseSlots, cancellationToken).ConfigureAwait(false);
		return await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException("Newly created account disappeared in the transaction.");
	}

	public static async Task<MySqlCloudAccountProvisionResult> ProvisionCloudAccountAsync(
		MySqlUnitOfWork unitOfWork, string provider, string subject, string accountId,
		int baseSlots = MySqlIdentityRules.DefaultBaseSlots, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		provider = MySqlIdentityRules.Provider(provider);
		subject = MySqlIdentityRules.Subject(subject);
		accountId = MySqlIdentityRules.AccountId(accountId);
		baseSlots = MySqlIdentityRules.BaseSlots(baseSlots);
		MySqlAccount account = await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		MySqlCloudIdentity identity = await LoadCloudIdentityForUpdateAsync(
			unitOfWork, provider, subject, cancellationToken).ConfigureAwait(false);
		if (identity != null)
		{
			if (!string.Equals(identity.AccountId, accountId, StringComparison.Ordinal))
				throw IdentityError("cloud_identity_in_use", "Cloud identity is already linked to another account.");
			if (account == null)
				throw IdentityError("account_not_found", "Account for the cloud identity does not exist.");
			return new MySqlCloudAccountProvisionResult(account, identity, false);
		}
		if (account != null)
			throw IdentityError("account_unlinked", "Account exists without this cloud identity; use an explicit link.");
		await InsertAccountAsync(unitOfWork, accountId, null, baseSlots, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_cloud_identities` (`provider`, `subject`, `account_id`, `linked_at_utc`, `revision`) "
			+ "VALUES (@provider, @subject, @account, UTC_TIMESTAMP(6), 1)", parameters =>
			{
				parameters.AddWithValue("@provider", provider);
				parameters.AddWithValue("@subject", subject);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		MySqlAccount created = await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException("Provisioned account disappeared in the transaction.");
		MySqlCloudIdentity linked = await LoadCloudIdentityForUpdateAsync(
			unitOfWork, provider, subject, cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException("Provisioned cloud identity disappeared in the transaction.");
		return new MySqlCloudAccountProvisionResult(created, linked, true);
	}

	public static async Task<MySqlCloudIdentity> LinkCloudIdentityAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string provider, string subject,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		provider = MySqlIdentityRules.Provider(provider);
		subject = MySqlIdentityRules.Subject(subject);
		MySqlAccount account = await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		if (account == null)
			throw IdentityError("account_not_found", "Account does not exist.");
		MySqlCloudIdentity identity = await LoadCloudIdentityForUpdateAsync(
			unitOfWork, provider, subject, cancellationToken).ConfigureAwait(false);
		if (identity != null)
		{
			if (!string.Equals(identity.AccountId, accountId, StringComparison.Ordinal))
				throw IdentityError("cloud_identity_in_use", "Cloud identity is already linked to another account.");
			return identity;
		}
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_cloud_identities` (`provider`, `subject`, `account_id`, `linked_at_utc`, `revision`) "
			+ "VALUES (@provider, @subject, @account, UTC_TIMESTAMP(6), 1)", parameters =>
			{
				parameters.AddWithValue("@provider", provider);
				parameters.AddWithValue("@subject", subject);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		return await LoadCloudIdentityForUpdateAsync(unitOfWork, provider, subject, cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException("Newly linked cloud identity disappeared in the transaction.");
	}

	public static async Task SetLocalPasswordAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string password, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		string passwordHash = MySqlIdentityRules.HashPassword(password);
		if (await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false) == null)
			throw IdentityError("account_not_found", "Account does not exist.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_accounts` SET `password_hash` = @hash, `updated_at_utc` = UTC_TIMESTAMP(6), `revision` = `revision` + 1 "
			+ "WHERE `account_id` = @account", parameters =>
			{
				parameters.AddWithValue("@hash", passwordHash);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlAccount> SetAccountStatusAsync(
		MySqlUnitOfWork unitOfWork, string accountId, bool enabled, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		if (await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false) == null)
			throw IdentityError("account_not_found", "Account does not exist.");
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_accounts` SET `status` = @status, `updated_at_utc` = UTC_TIMESTAMP(6), `revision` = `revision` + 1 "
			+ "WHERE `account_id` = @account", parameters =>
			{
				parameters.AddWithValue("@status", enabled ? "active" : "disabled");
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		return await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException("Updated account disappeared in the transaction.");
	}

	public static async Task<MySqlAccountBan> BanAccountAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string reason, string source, TimeSpan? duration = null,
		CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		reason = MySqlIdentityRules.BanReason(reason);
		source = MySqlIdentityRules.BanSource(source);
		long? microseconds = duration.HasValue
			? MySqlStorageValidation.Microseconds(duration.Value, nameof(duration))
			: null;
		if (await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false) == null)
			throw IdentityError("account_not_found", "Account does not exist.");
		using MySqlCommand command = unitOfWork.CreateCommand(
			"INSERT INTO `s9_account_bans` (`account_id`, `reason`, `source`, `starts_at_utc`, `expires_at_utc`, `created_at_utc`) "
			+ "VALUES (@account, @reason, @source, UTC_TIMESTAMP(6), "
			+ (microseconds.HasValue ? "TIMESTAMPADD(MICROSECOND, @ttl, UTC_TIMESTAMP(6))" : "NULL")
			+ ", UTC_TIMESTAMP(6))");
		command.Parameters.AddWithValue("@account", accountId);
		command.Parameters.AddWithValue("@reason", reason);
		command.Parameters.AddWithValue("@source", source);
		if (microseconds.HasValue)
			command.Parameters.AddWithValue("@ttl", microseconds.Value);
		int affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
		if (affected != 1)
			throw new MySqlStorageException("Account ban insert affected " + affected + " rows.");
		ulong banId = checked((ulong)command.LastInsertedId);
		MySqlAccountBan ban = await LoadBanByIdAsync(unitOfWork, banId, cancellationToken).ConfigureAwait(false);
		return ban ?? throw new InvalidOperationException("Inserted account ban disappeared in the transaction.");
	}

	public static async Task<bool> RevokeBanAsync(
		MySqlUnitOfWork unitOfWork, string accountId, ulong banId, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		if (banId == 0)
			throw new ArgumentOutOfRangeException(nameof(banId));
		if (await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false) == null)
			throw IdentityError("account_not_found", "Account does not exist.");
		int affected = await unitOfWork.ExecuteAsync(
			"UPDATE `s9_account_bans` SET `revoked_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `ban_id` = @ban AND `account_id` = @account AND `revoked_at_utc` IS NULL "
			+ "AND (`expires_at_utc` IS NULL OR `expires_at_utc` > UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@ban", banId);
				parameters.AddWithValue("@account", accountId);
			}, cancellationToken).ConfigureAwait(false);
		return affected == 1;
	}

	public static async Task<MySqlAccountBan> GetActiveBanAsync(
		MySqlConnectionFactory factory, string accountId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(
			BanSelect + " WHERE `account_id` = @account AND `revoked_at_utc` IS NULL "
			+ "AND (`expires_at_utc` IS NULL OR `expires_at_utc` > UTC_TIMESTAMP(6)) "
			+ "ORDER BY `ban_id` DESC LIMIT 1", connection);
		command.Parameters.AddWithValue("@account", accountId);
		return await ReadBanAsync(command, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlAccountBan> FindBanAsync(
		MySqlConnectionFactory factory, ulong banId, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		if (banId == 0)
			throw new ArgumentOutOfRangeException(nameof(banId));
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlCommand command = new MySqlCommand(BanSelect + " WHERE `ban_id` = @ban", connection);
		command.Parameters.AddWithValue("@ban", banId);
		return await ReadBanAsync(command, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlLoginDecision> VerifyLocalLoginAsync(
		MySqlConnectionFactory factory, string accountId, string password, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		MySqlAccount account = await FindAccountAsync(factory, accountId, cancellationToken).ConfigureAwait(false);
		if (account == null || !MySqlIdentityRules.VerifyPassword(password, account.PasswordHash))
			return new MySqlLoginDecision(false, "invalid_credentials", account, null, null);
		return await EvaluateLoginAsync(factory, account, null, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<MySqlLoginDecision> VerifyCloudLoginAsync(
		MySqlConnectionFactory factory, string provider, string subject, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		MySqlCloudIdentity identity = await FindCloudIdentityAsync(factory, provider, subject, cancellationToken)
			.ConfigureAwait(false);
		if (identity == null)
			return new MySqlLoginDecision(false, "cloud_not_linked", null, null, null);
		MySqlAccount account = await FindAccountAsync(factory, identity.AccountId, cancellationToken).ConfigureAwait(false);
		if (account == null)
			return new MySqlLoginDecision(false, "account_not_found", null, identity, null);
		return await EvaluateLoginAsync(factory, account, identity, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<MySqlLoginDecision> EvaluateLoginAsync(
		MySqlConnectionFactory factory, MySqlAccount account, MySqlCloudIdentity identity,
		CancellationToken cancellationToken)
	{
		MySqlAccountBan activeBan = await GetActiveBanAsync(factory, account.AccountId, cancellationToken).ConfigureAwait(false);
		if (!string.Equals(account.Status, "active", StringComparison.Ordinal))
			return new MySqlLoginDecision(false, "account_disabled", account, identity, activeBan);
		if (activeBan != null)
			return new MySqlLoginDecision(false, "account_banned", account, identity, activeBan);
		return new MySqlLoginDecision(true, "ok", account, identity, null);
	}

	private static async Task InsertAccountAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string passwordHash, int baseSlots,
		CancellationToken cancellationToken)
	{
		MySqlAccount existing = await LoadAccountForUpdateAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		if (existing != null)
			throw IdentityError("account_exists", "Account already exists.");
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_accounts` (`account_id`, `created_at_utc`, `updated_at_utc`, `password_hash`, `status`, `revision`) "
			+ "VALUES (@account, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), @hash, 'active', 1)", parameters =>
			{
				parameters.AddWithValue("@account", accountId);
				parameters.AddWithValue("@hash", (object)passwordHash ?? DBNull.Value);
			}, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_account_roster` (`account_id`, `base_slots`, `extra_slots`, `revision`, `updated_at_utc`) "
			+ "VALUES (@account, @base, 0, 1, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@account", accountId);
				parameters.AddWithValue("@base", baseSlots);
			}, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<MySqlAccount> LoadAccountForUpdateAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(AccountSelect + " WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		return await ReadAccountAsync(command, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<MySqlCloudIdentity> LoadCloudIdentityForUpdateAsync(
		MySqlUnitOfWork unitOfWork, string provider, string subject, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			IdentitySelect + " WHERE `provider` = @provider AND `subject` = @subject FOR UPDATE");
		command.Parameters.AddWithValue("@provider", provider);
		command.Parameters.AddWithValue("@subject", subject);
		return await ReadIdentityAsync(command, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<MySqlAccountBan> LoadBanByIdAsync(
		MySqlUnitOfWork unitOfWork, ulong banId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(BanSelect + " WHERE `ban_id` = @ban");
		command.Parameters.AddWithValue("@ban", banId);
		return await ReadBanAsync(command, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<MySqlAccount> ReadAccountAsync(MySqlCommand command, CancellationToken cancellationToken)
	{
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlAccount(
			reader.GetString(0), Utc(reader.GetDateTime(1)), Utc(reader.GetDateTime(2)),
			reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetUInt64(5));
	}

	private static async Task<MySqlCloudIdentity> ReadIdentityAsync(MySqlCommand command, CancellationToken cancellationToken)
	{
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlCloudIdentity(
			reader.GetString(0), reader.GetString(1), reader.GetString(2), Utc(reader.GetDateTime(3)), reader.GetUInt64(4));
	}

	private static async Task<MySqlAccountBan> ReadBanAsync(MySqlCommand command, CancellationToken cancellationToken)
	{
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlAccountBan(
			reader.GetUInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
			Utc(reader.GetDateTime(4)), reader.IsDBNull(5) ? null : Utc(reader.GetDateTime(5)),
			Utc(reader.GetDateTime(6)), reader.IsDBNull(7) ? null : Utc(reader.GetDateTime(7)));
	}

	private static DateTime Utc(DateTime value)
	{
		return DateTime.SpecifyKind(value, DateTimeKind.Utc);
	}

	private static MySqlIdentityException IdentityError(string code, string message)
	{
		return new MySqlIdentityException(code, message);
	}
}
