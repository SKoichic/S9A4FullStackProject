using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace FreshRoot;

internal sealed record MySqlMailAttachment(
	int Index, string Kind, uint ItemId, int Quantity, string AttributesJson, bool Claimed,
	long? ClaimedAtUnix, int? ClaimOwnerCharacterId, ulong Revision);

internal sealed record MySqlMail(
	long MailId, int CharacterId, string MailKey, int? SenderCharacterId, string SenderName, string Title,
	string Body, long CreatedAtUnix, long? ExpiresAtUnix, bool IsRead, bool IsSaved, bool IsDeleted,
	ulong Revision, DateTime UpdatedAtUtc, IReadOnlyList<MySqlMailAttachment> Attachments);

internal sealed record MySqlMailAttachmentDraft(string Kind, uint ItemId, int Quantity, string AttributesJson = null);

internal sealed record MySqlMailDraft(
	int? SenderCharacterId, string SenderName, string Title, string Body, long? ExpiresAtUnix,
	IReadOnlyList<MySqlMailAttachmentDraft> Attachments);

internal sealed record MySqlMailDelivery(MySqlMail Mail, bool Created);

internal sealed record MySqlMailboxSnapshot(
	int CharacterId, long UnreadCount, IReadOnlyList<MySqlMail> Mails);

// B4 mail: per-character inbox and attachments. Delivery and claim idempotency
// uses B0 s9_receipts so replays return the original result and conflicting
// payloads are rejected. Claim moves assets through B3 inside the same UoW.
internal static class MySqlMailRepository
{
	internal const string MailScope = "b4.mail";
	internal const string ClaimScope = "b4.claim";
	internal const string SequenceScope = "b4.mail";
	internal const string SequenceName = "mail_id";
	internal const int MaxAttachments = 32;
	internal const int MaxBodyLength = 8192;
	internal const string KindItem = "item";
	internal const string KindGold = "gold";
	internal const string KindCera = "cera";

	internal static async Task<bool> HasClaimableAttachmentsAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand("""
			SELECT 1 FROM s9_character_mails m JOIN s9_mail_attachments a USING (character_id, mail_id)
			WHERE m.character_id = @id AND m.is_deleted = 0 AND a.claimed = 0
			  AND (m.expires_at_unix IS NULL OR m.expires_at_unix >= UNIX_TIMESTAMP()) LIMIT 1
			""");
		command.Parameters.AddWithValue("@id", characterId);
		return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) != null;
	}

	public static async Task<MySqlMailDelivery> SendMailAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, string deliveryKey,
		MySqlMailDraft draft, long? nowUnix = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		if (draft == null)
			throw new ArgumentNullException(nameof(draft));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		deliveryKey = MySqlStorageValidation.AsciiToken(deliveryKey, nameof(deliveryKey), 128);
		ValidateDraft(draft);
		long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		if (now < 0 || draft.ExpiresAtUnix.HasValue && draft.ExpiresAtUnix.Value < now)
			throw Error("mail_expiry_invalid", "Mail creation must be nonnegative and expiry must not precede creation.");
		string requestHash = HashDraft(draft);
		string operationKey = characterId.ToString(CultureInfo.InvariantCulture) + ":" + deliveryKey;

		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);

		MySqlStoredReceipt? existing = await MySqlReceiptStore.FindAsync(unitOfWork, MailScope, operationKey, cancellationToken)
			.ConfigureAwait(false);
		if (existing != null)
		{
			if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
				throw new MySqlDomainException("mail_delivery_conflict", "Mail delivery key was already used with a different payload.");
			long originalMailId = ParseMailId(existing.ResultJson);
			MySqlMail original = await ReadMailAsync(unitOfWork, characterId, originalMailId, cancellationToken).ConfigureAwait(false);
			if (original == null)
				throw new MySqlDomainException("mail_delivery_receipt_orphan", "Mail delivery receipt references a missing mail.");
			return new MySqlMailDelivery(original, false);
		}

		long mailId = await MySqlSequences.AllocateOneAsync(unitOfWork, SequenceScope, SequenceName,
			long.MaxValue - 1, cancellationToken).ConfigureAwait(false);
		await unitOfWork.ExecuteAsync(
			"INSERT INTO `s9_character_mails` (`character_id`, `mail_id`, `mail_key`, `sender_character_id`, "
			+ "`sender_name`, `title`, `body`, `created_at_unix`, `expires_at_unix`, `is_read`, `is_saved`, "
			+ "`is_deleted`, `revision`, `updated_at_utc`) VALUES (@character, @mail, @key, @sender, @senderName, "
			+ "@title, @body, @created, @expires, 0, 0, 0, 1, UTC_TIMESTAMP(6))", parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@mail", mailId);
				parameters.AddWithValue("@key", deliveryKey);
				parameters.AddWithValue("@sender", draft.SenderCharacterId.HasValue ?
					(object)draft.SenderCharacterId.Value : DBNull.Value);
				parameters.AddWithValue("@senderName", draft.SenderName);
				parameters.AddWithValue("@title", draft.Title);
				parameters.AddWithValue("@body", draft.Body);
				parameters.AddWithValue("@created", now);
				parameters.AddWithValue("@expires", draft.ExpiresAtUnix.HasValue ?
					(object)draft.ExpiresAtUnix.Value : DBNull.Value);
			}, cancellationToken).ConfigureAwait(false);
		for (int i = 0; i < draft.Attachments.Count; i++)
		{
			MySqlMailAttachmentDraft attachment = draft.Attachments[i];
			await unitOfWork.ExecuteAsync(
				"INSERT INTO `s9_mail_attachments` (`character_id`, `mail_id`, `attachment_index`, `kind`, `item_id`, "
				+ "`quantity`, `attributes`, `claimed`, `claimed_at_unix`, `claim_owner_character_id`, `revision`) "
				+ "VALUES (@character, @mail, @index, @kind, @item, @quantity, @attributes, 0, NULL, NULL, 1)", parameters =>
				{
					parameters.AddWithValue("@character", characterId);
					parameters.AddWithValue("@mail", mailId);
					parameters.AddWithValue("@index", i);
					parameters.AddWithValue("@kind", attachment.Kind);
					parameters.AddWithValue("@item", attachment.ItemId);
					parameters.AddWithValue("@quantity", attachment.Quantity);
					parameters.AddWithValue("@attributes", attachment.AttributesJson == null
						? DBNull.Value : (object)attachment.AttributesJson);
				}, cancellationToken).ConfigureAwait(false);
		}
		string resultJson = "{\"mailId\":" + mailId.ToString(CultureInfo.InvariantCulture) + "}";
		await MySqlReceiptStore.InsertAsync(unitOfWork, MailScope, operationKey, requestHash,
			resultJson, cancellationToken: cancellationToken).ConfigureAwait(false);
		MySqlMail created = await ReadMailAsync(unitOfWork, characterId, mailId, cancellationToken).ConfigureAwait(false);
		if (created == null)
			throw new MySqlStorageException("Inserted mail disappeared inside its transaction.");
		return new MySqlMailDelivery(created, true);
	}

	public static async Task<MySqlMailboxSnapshot> LoadMailboxAsync(
		MySqlConnectionFactory factory, string accountId, int characterId, long nowUnix,
		bool includeDeleted = false, CancellationToken cancellationToken = default)
	{
		if (factory == null)
			throw new ArgumentNullException(nameof(factory));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await using MySqlConnection connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
		using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
		await RequireCharacterAsync(connection, transaction, accountId, characterId, cancellationToken).ConfigureAwait(false);
		var mails = new List<MySqlMail>();
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `mail_id`, `character_id`, `mail_key`, `sender_character_id`, `sender_name`, `title`, `body`, "
			+ "`created_at_unix`, `expires_at_unix`, `is_read`, `is_saved`, `is_deleted`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_mails` WHERE `character_id` = @character"
			+ (includeDeleted ? "" : " AND `is_deleted` = 0")
			+ " ORDER BY `created_at_unix` DESC, `mail_id` DESC", connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				mails.Add(new MySqlMail(
					reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2),
					reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
					reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt64(7),
					reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.GetBoolean(9), reader.GetBoolean(10),
					reader.GetBoolean(11), reader.GetUInt64(12), Utc(reader.GetDateTime(13)),
					Array.Empty<MySqlMailAttachment>()));
			}
		}
		var attachments = new Dictionary<long, List<MySqlMailAttachment>>();
		using (MySqlCommand command = new MySqlCommand(
			"SELECT `mail_id`, `attachment_index`, `kind`, `item_id`, `quantity`, CAST(`attributes` AS CHAR), "
			+ "`claimed`, `claimed_at_unix`, `claim_owner_character_id`, `revision` FROM `s9_mail_attachments` "
			+ "WHERE `character_id` = @character ORDER BY `mail_id`, `attachment_index`", connection, transaction))
		{
			command.Parameters.AddWithValue("@character", characterId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				long mailId = reader.GetInt64(0);
				if (!attachments.TryGetValue(mailId, out List<MySqlMailAttachment>? list))
				{
					list = new List<MySqlMailAttachment>();
					attachments[mailId] = list;
				}
				list.Add(new MySqlMailAttachment(
					Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture), reader.GetString(2),
					reader.GetUInt32(3), Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
					reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6),
					reader.IsDBNull(7) ? null : reader.GetInt64(7),
					reader.IsDBNull(8) ? null : Convert.ToInt32(reader.GetValue(8), CultureInfo.InvariantCulture),
					reader.GetUInt64(9)));
			}
		}
		for (int i = 0; i < mails.Count; i++)
		{
			mails[i] = mails[i] with
			{
				Attachments = attachments.TryGetValue(mails[i].MailId, out List<MySqlMailAttachment>? rows)
					? rows.ToArray() : Array.Empty<MySqlMailAttachment>()
			};
		}
		long unread = mails.LongCount(m => !m.IsRead && !m.IsDeleted
			&& (!m.ExpiresAtUnix.HasValue || m.ExpiresAtUnix.Value >= nowUnix));
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return new MySqlMailboxSnapshot(characterId, unread, mails);
	}

	public static async Task<MySqlMail> SetMailFlagsAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, long mailId, ulong expectedRevision,
		bool? isRead, bool? isSaved, bool? isDeleted, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);
		MySqlMail mail = await LockMailAsync(unitOfWork, characterId, mailId, cancellationToken).ConfigureAwait(false);
		if (mail.Revision != expectedRevision)
			throw Error("mail_revision_conflict", "Mail revision does not match.");
		bool read = isRead ?? mail.IsRead;
		bool saved = isSaved ?? mail.IsSaved;
		bool deleted = isDeleted ?? mail.IsDeleted;
		if (deleted && !mail.IsDeleted && mail.Attachments.Any(a => !a.Claimed))
			throw Error("mail_unclaimed_attachments", "Mail with unclaimed attachments cannot be deleted.");
		if (read == mail.IsRead && saved == mail.IsSaved && deleted == mail.IsDeleted)
			return mail;
		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_mails` SET `is_read` = @read, `is_saved` = @saved, `is_deleted` = @deleted, "
			+ "`revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `character_id` = @character AND `mail_id` = @mail AND `revision` = @revision", parameters =>
			{
				parameters.AddWithValue("@read", read ? 1 : 0);
				parameters.AddWithValue("@saved", saved ? 1 : 0);
				parameters.AddWithValue("@deleted", deleted ? 1 : 0);
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@mail", mailId);
				parameters.AddWithValue("@revision", expectedRevision);
			}, cancellationToken).ConfigureAwait(false);
		MySqlMail updated = await ReadMailAsync(unitOfWork, characterId, mailId, cancellationToken).ConfigureAwait(false);
		return updated ?? throw new MySqlStorageException("Updated mail disappeared inside its transaction.");
	}

	public static async Task<MySqlMail> ClaimAttachmentAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, long mailId, int attachmentIndex,
		string requestKey, long? nowUnix = null, CancellationToken cancellationToken = default)
	{
		if (unitOfWork == null)
			throw new ArgumentNullException(nameof(unitOfWork));
		accountId = MySqlIdentityRules.AccountId(accountId);
		ValidateCharacterId(characterId);
		if (attachmentIndex < 0 || attachmentIndex >= MaxAttachments)
			throw new ArgumentOutOfRangeException(nameof(attachmentIndex));
		requestKey = MySqlStorageValidation.AsciiToken(requestKey, nameof(requestKey), 64);
		long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		if (now < 0) throw Error("mail_time_invalid", "Mail claim time must be nonnegative.");
		string operationKey = characterId.ToString(CultureInfo.InvariantCulture) + ":"
			+ mailId.ToString(CultureInfo.InvariantCulture) + ":" + attachmentIndex.ToString(CultureInfo.InvariantCulture)
			+ ":" + requestKey;
		string requestHash = HashString("claim|" + operationKey);

		await LockActiveAccountAsync(unitOfWork, accountId, cancellationToken).ConfigureAwait(false);
		await LockCharacterAsync(unitOfWork, accountId, characterId, cancellationToken).ConfigureAwait(false);

		MySqlStoredReceipt? existing = await MySqlReceiptStore.FindAsync(unitOfWork, ClaimScope, operationKey, cancellationToken)
			.ConfigureAwait(false);
		if (existing != null)
		{
			if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
				throw new MySqlDomainException("mail_claim_conflict", "Mail claim key was already used with a different request.");
			MySqlMail replay = await ReadMailAsync(unitOfWork, characterId, mailId, cancellationToken).ConfigureAwait(false);
			if (replay == null)
				throw new MySqlDomainException("mail_not_found", "Mail does not exist for this character.");
			return replay;
		}

		MySqlMail mail = await LockMailAsync(unitOfWork, characterId, mailId, cancellationToken).ConfigureAwait(false);
		if (mail.IsDeleted)
			throw Error("mail_deleted", "Deleted mail cannot be claimed.");
		if (mail.ExpiresAtUnix.HasValue && mail.ExpiresAtUnix.Value < now)
			throw Error("mail_expired", "Expired mail cannot be claimed.");
		MySqlMailAttachment attachment = mail.Attachments.FirstOrDefault(a => a.Index == attachmentIndex)
			?? throw Error("attachment_not_found", "Mail attachment does not exist.");
		if (attachment.Claimed)
			throw Error("attachment_already_claimed", "Mail attachment was already claimed.");

		switch (attachment.Kind)
		{
		case KindItem:
		{
			int slot = await FindFreeInventorySlotAsync(unitOfWork, characterId, cancellationToken).ConfigureAwait(false);
			if (slot < 0)
				throw Error("inventory_full", "Character inventory has no free slot for the mail attachment.");
			await MySqlB3Repository.AddCharacterItemAsync(unitOfWork, accountId, characterId, MySqlB3Repository.ContainerInventory,
				slot, attachment.ItemId, attachment.Quantity, attachment.AttributesJson, cancellationToken).ConfigureAwait(false);
			break;
		}
		case KindGold:
		{
			MySqlCharacterWallet wallet = await LockCharacterWalletAsync(unitOfWork, characterId, MySqlB3Repository.CurrencyGold,
				cancellationToken).ConfigureAwait(false);
			if (wallet == null)
				throw Error("wallet_not_found", "Character gold wallet does not exist.");
			await MySqlB3Repository.AdjustGoldAsync(unitOfWork, accountId, characterId, attachment.Quantity,
				wallet.Revision, cancellationToken).ConfigureAwait(false);
			break;
		}
		case KindCera:
		{
			MySqlAccountWallet wallet = await LockAccountWalletAsync(unitOfWork, accountId, MySqlB3Repository.CurrencyCera,
				cancellationToken).ConfigureAwait(false);
			if (wallet == null)
				throw Error("wallet_not_found", "Account cera wallet does not exist.");
			await MySqlB3Repository.AdjustAccountWalletAsync(unitOfWork, accountId, MySqlB3Repository.CurrencyCera,
				attachment.Quantity, wallet.Revision, cancellationToken).ConfigureAwait(false);
			break;
		}
		default:
			throw Error("attachment_kind_invalid", "Mail attachment kind is not supported.");
		}

		await unitOfWork.ExecuteAsync(
			"UPDATE `s9_mail_attachments` SET `claimed` = 1, `claimed_at_unix` = @now, "
			+ "`claim_owner_character_id` = @character, `revision` = `revision` + 1 "
			+ "WHERE `character_id` = @character AND `mail_id` = @mail AND `attachment_index` = @index AND `claimed` = 0",
			parameters =>
			{
				parameters.AddWithValue("@now", now);
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@mail", mailId);
				parameters.AddWithValue("@index", attachmentIndex);
			}, cancellationToken).ConfigureAwait(false);
		int mailRows = await unitOfWork.ExecuteAsync(
			"UPDATE `s9_character_mails` SET `revision` = `revision` + 1, `updated_at_utc` = UTC_TIMESTAMP(6) "
			+ "WHERE `character_id` = @character AND `mail_id` = @mail", parameters =>
			{
				parameters.AddWithValue("@character", characterId);
				parameters.AddWithValue("@mail", mailId);
			}, cancellationToken).ConfigureAwait(false);
		if (mailRows != 1)
			throw new MySqlStorageException("Mail claim revision update affected " + mailRows + " rows.");
		string resultJson = "{\"mailId\":" + mailId.ToString(CultureInfo.InvariantCulture)
			+ ",\"attachmentIndex\":" + attachmentIndex.ToString(CultureInfo.InvariantCulture) + "}";
		await MySqlReceiptStore.InsertAsync(unitOfWork, ClaimScope, operationKey, requestHash, resultJson,
			cancellationToken: cancellationToken).ConfigureAwait(false);
		MySqlMail updated = await ReadMailAsync(unitOfWork, characterId, mailId, cancellationToken).ConfigureAwait(false);
		return updated ?? throw new MySqlStorageException("Claimed mail disappeared inside its transaction.");
	}

	private static async Task<int> FindFreeInventorySlotAsync(
		MySqlUnitOfWork unitOfWork, int characterId, CancellationToken cancellationToken)
	{
		var used = new HashSet<int>();
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `slot_index` FROM `s9_character_items` WHERE `character_id` = @character "
			+ "AND `container` = 'inventory' FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			used.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
		for (int slot = 0; slot < MySqlB3Repository.InventoryCapacity; slot++)
			if (!used.Contains(slot))
				return slot;
		return -1;
	}

	private static async Task<MySqlMail> LockMailAsync(
		MySqlUnitOfWork unitOfWork, int characterId, long mailId, CancellationToken cancellationToken)
	{
		MySqlMail? mail = await ReadMailCoreAsync(unitOfWork.CreateCommand(
			"SELECT `mail_id`, `character_id`, `mail_key`, `sender_character_id`, `sender_name`, `title`, `body`, "
			+ "`created_at_unix`, `expires_at_unix`, `is_read`, `is_saved`, `is_deleted`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_mails` WHERE `character_id` = @character AND `mail_id` = @mail FOR UPDATE"),
			characterId, mailId, cancellationToken).ConfigureAwait(false);
		if (mail == null)
			throw Error("mail_not_found", "Mail does not exist for this character.");
		var attachments = new List<MySqlMailAttachment>();
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `attachment_index`, `kind`, `item_id`, `quantity`, CAST(`attributes` AS CHAR), `claimed`, "
			+ "`claimed_at_unix`, `claim_owner_character_id`, `revision` FROM `s9_mail_attachments` "
			+ "WHERE `character_id` = @character AND `mail_id` = @mail ORDER BY `attachment_index` FOR UPDATE"))
		{
			command.Parameters.AddWithValue("@character", characterId);
			command.Parameters.AddWithValue("@mail", mailId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				attachments.Add(MapAttachment(reader, 0));
		}
		return mail with { Attachments = attachments };
	}

	private static async Task<MySqlMail?> ReadMailAsync(
		MySqlUnitOfWork unitOfWork, int characterId, long mailId, CancellationToken cancellationToken)
	{
		MySqlMail? mail = await ReadMailCoreAsync(unitOfWork.CreateCommand(
			"SELECT `mail_id`, `character_id`, `mail_key`, `sender_character_id`, `sender_name`, `title`, `body`, "
			+ "`created_at_unix`, `expires_at_unix`, `is_read`, `is_saved`, `is_deleted`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_mails` WHERE `character_id` = @character AND `mail_id` = @mail"),
			characterId, mailId, cancellationToken).ConfigureAwait(false);
		if (mail == null)
			return null;
		var attachments = new List<MySqlMailAttachment>();
		using (MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `attachment_index`, `kind`, `item_id`, `quantity`, CAST(`attributes` AS CHAR), `claimed`, "
			+ "`claimed_at_unix`, `claim_owner_character_id`, `revision` FROM `s9_mail_attachments` "
			+ "WHERE `character_id` = @character AND `mail_id` = @mail ORDER BY `attachment_index`"))
		{
			command.Parameters.AddWithValue("@character", characterId);
			command.Parameters.AddWithValue("@mail", mailId);
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				attachments.Add(MapAttachment(reader, 0));
		}
		return mail with { Attachments = attachments };
	}

	private static async Task<MySqlMail?> ReadMailCoreAsync(
		MySqlCommand command, int characterId, long mailId, CancellationToken cancellationToken)
	{
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@mail", mailId);
		using (command)
		{
			using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				return null;
			return new MySqlMail(
				reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2),
				reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
				reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt64(7),
				reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.GetBoolean(9), reader.GetBoolean(10),
				reader.GetBoolean(11), reader.GetUInt64(12), Utc(reader.GetDateTime(13)),
				Array.Empty<MySqlMailAttachment>());
		}
	}

	private static MySqlMailAttachment MapAttachment(MySqlDataReader reader, int offset)
	{
		return new MySqlMailAttachment(
			Convert.ToInt32(reader.GetValue(offset + 0), CultureInfo.InvariantCulture), reader.GetString(offset + 1),
			reader.GetUInt32(offset + 2), Convert.ToInt32(reader.GetValue(offset + 3), CultureInfo.InvariantCulture),
			reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4), reader.GetBoolean(offset + 5),
			reader.IsDBNull(offset + 6) ? null : reader.GetInt64(offset + 6),
			reader.IsDBNull(offset + 7) ? null : Convert.ToInt32(reader.GetValue(offset + 7), CultureInfo.InvariantCulture),
			reader.GetUInt64(offset + 8));
	}

	private static async Task RequireCharacterAsync(
		MySqlConnection connection, MySqlTransaction transaction, string accountId, int characterId,
		CancellationToken cancellationToken)
	{
		using MySqlCommand command = new MySqlCommand(
			"SELECT `account_id` FROM `s9_characters` WHERE `character_id` = @character", connection, transaction);
		command.Parameters.AddWithValue("@character", characterId);
		object? owner = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (owner == null || owner == DBNull.Value || !string.Equals(Convert.ToString(owner, CultureInfo.InvariantCulture),
			accountId, StringComparison.Ordinal))
			throw Error("character_not_found", "Character does not exist on this account.");
	}

	private static async Task LockActiveAccountAsync(
		MySqlUnitOfWork unitOfWork, string accountId, CancellationToken cancellationToken)
	{
		accountId = MySqlIdentityRules.AccountId(accountId);
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `status` FROM `s9_accounts` WHERE `account_id` = @account FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		object? status = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (status == null || status == DBNull.Value)
			throw Error("account_not_found", "Account does not exist.");
		if (!string.Equals(Convert.ToString(status, CultureInfo.InvariantCulture), "active", StringComparison.Ordinal))
			throw Error("account_disabled", "Account is disabled.");
	}

	private static async Task LockCharacterAsync(
		MySqlUnitOfWork unitOfWork, string accountId, int characterId, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id` FROM `s9_characters` WHERE `character_id` = @character FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		object? owner = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		if (owner == null || owner == DBNull.Value || !string.Equals(Convert.ToString(owner, CultureInfo.InvariantCulture),
			accountId, StringComparison.Ordinal))
			throw Error("character_not_found", "Character does not exist on this account.");
	}

	private static async Task<MySqlCharacterWallet> LockCharacterWalletAsync(
		MySqlUnitOfWork unitOfWork, int characterId, string currency, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `character_id`, `currency`, `balance`, `revision`, `updated_at_utc` "
			+ "FROM `s9_character_wallets` WHERE `character_id` = @character AND `currency` = @currency FOR UPDATE");
		command.Parameters.AddWithValue("@character", characterId);
		command.Parameters.AddWithValue("@currency", currency);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlCharacterWallet(reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2),
			reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
	}

	private static async Task<MySqlAccountWallet> LockAccountWalletAsync(
		MySqlUnitOfWork unitOfWork, string accountId, string currency, CancellationToken cancellationToken)
	{
		using MySqlCommand command = unitOfWork.CreateCommand(
			"SELECT `account_id`, `currency`, `balance`, `revision`, `updated_at_utc` FROM `s9_account_wallets` "
			+ "WHERE `account_id` = @account AND `currency` = @currency FOR UPDATE");
		command.Parameters.AddWithValue("@account", accountId);
		command.Parameters.AddWithValue("@currency", currency);
		using MySqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			return null;
		return new MySqlAccountWallet(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
			reader.GetUInt64(3), Utc(reader.GetDateTime(4)));
	}

	private static void ValidateDraft(MySqlMailDraft draft)
	{
		if (draft.SenderCharacterId is < 1 or > (int)MySqlIdentityRules.MaxCharacterId)
			throw Error("mail_invalid", "Sender character ID must be 1-65535.");
		if (string.IsNullOrWhiteSpace(draft.SenderName) || draft.SenderName.Length > 64
			|| draft.SenderName.Any(char.IsControl))
			throw Error("mail_invalid", "Sender name must be 1-64 non-control characters.");
		if (draft.Title == null || draft.Title.Length > 128 || draft.Title.Any(char.IsControl))
			throw Error("mail_invalid", "Mail title must be at most 128 characters without control characters.");
		if (draft.Body == null || draft.Body.Length > MaxBodyLength)
			throw Error("mail_invalid", "Mail body is missing or too long.");
		if (draft.Attachments == null || draft.Attachments.Count > MaxAttachments)
			throw Error("mail_invalid", "Mail attachments must be 0-32 entries.");
		for (int i = 0; i < draft.Attachments.Count; i++)
		{
			MySqlMailAttachmentDraft attachment = draft.Attachments[i];
			if (attachment == null)
				throw Error("mail_invalid", "Mail attachment is null.");
			switch (attachment.Kind)
			{
			case KindItem:
				if (attachment.ItemId == 0 || attachment.Quantity < 1)
					throw Error("mail_invalid", "Item attachment needs item ID and positive quantity.");
				if (attachment.AttributesJson != null)
				{
					if (Encoding.UTF8.GetByteCount(attachment.AttributesJson) > MySqlB3Repository.MaxAttributesBytes)
						throw Error("mail_invalid", "Item attachment attributes are too large.");
					try
					{
						using JsonDocument parsed = JsonDocument.Parse(attachment.AttributesJson);
						if (parsed.RootElement.ValueKind != JsonValueKind.Object)
							throw Error("mail_invalid", "Item attachment attributes must be a JSON object.");
					}
					catch (JsonException)
					{
						throw Error("mail_invalid", "Item attachment attributes are not valid JSON.");
					}
				}
				break;
			case KindGold:
			case KindCera:
				if (attachment.ItemId != 0 || attachment.Quantity < 1 || attachment.AttributesJson != null)
					throw Error("mail_invalid", "Currency attachments need a positive amount without item ID or attributes.");
				break;
			default:
				throw Error("mail_invalid", "Mail attachment kind is not supported.");
			}
		}
	}

	private static string HashDraft(MySqlMailDraft draft)
	{
		var builder = new StringBuilder();
		builder.Append(draft.SenderCharacterId?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
			.Append(draft.SenderName).Append('|').Append(draft.Title).Append('|').Append(draft.Body).Append('|')
			.Append(draft.ExpiresAtUnix?.ToString(CultureInfo.InvariantCulture) ?? "-");
		foreach (MySqlMailAttachmentDraft attachment in draft.Attachments)
		{
			builder.Append('|').Append(attachment.Kind).Append(':').Append(attachment.ItemId.ToString(CultureInfo.InvariantCulture))
				.Append(':').Append(attachment.Quantity.ToString(CultureInfo.InvariantCulture)).Append(':')
				.Append(attachment.AttributesJson ?? "-");
		}
		return HashString(builder.ToString());
	}

	private static string HashString(string value)
	{
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
	}

	private static long ParseMailId(string resultJson)
	{
		try
		{
			using JsonDocument parsed = JsonDocument.Parse(resultJson);
			if (parsed.RootElement.ValueKind == JsonValueKind.Object
				&& parsed.RootElement.TryGetProperty("mailId", out JsonElement value)
				&& value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long mailId) && mailId > 0)
				return mailId;
		}
		catch (JsonException)
		{
		}
		throw new MySqlStorageException("Stored mail receipt result is malformed.");
	}

	private static void ValidateCharacterId(int characterId)
	{
		if (characterId < 1 || characterId > MySqlIdentityRules.MaxCharacterId)
			throw new ArgumentOutOfRangeException(nameof(characterId), "characterId must be 1-65535.");
	}

	private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

	private static MySqlDomainException Error(string code, string message) => new MySqlDomainException(code, message);
}
