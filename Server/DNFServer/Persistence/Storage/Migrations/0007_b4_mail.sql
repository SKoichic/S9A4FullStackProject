-- B4 mail: per-character inbox, itemized attachments and delivery receipts
-- (delivery/claim idempotency uses B0 s9_receipts with scope b4.mail/b4.claim).

CREATE TABLE IF NOT EXISTS `s9_character_mails` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `mail_id` BIGINT UNSIGNED NOT NULL,
  `mail_key` VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `sender_character_id` SMALLINT UNSIGNED NULL,
  `sender_name` VARCHAR(64) NOT NULL,
  `title` VARCHAR(128) NOT NULL,
  `body` TEXT NOT NULL,
  `created_at_unix` BIGINT UNSIGNED NOT NULL,
  `expires_at_unix` BIGINT UNSIGNED NULL,
  `is_read` TINYINT(1) NOT NULL DEFAULT 0,
  `is_saved` TINYINT(1) NOT NULL DEFAULT 0,
  `is_deleted` TINYINT(1) NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`, `mail_id`),
  UNIQUE KEY `uq_s9_character_mails_key` (`character_id`, `mail_key`),
  KEY `ix_s9_character_mails_created` (`character_id`, `created_at_unix`),
  CONSTRAINT `fk_s9_character_mails_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_mails_flags` CHECK (`is_read` IN (0, 1) AND `is_saved` IN (0, 1) AND `is_deleted` IN (0, 1)),
  CONSTRAINT `ck_s9_character_mails_revision` CHECK (`revision` >= 1),
  CONSTRAINT `ck_s9_character_mails_expiry` CHECK (`expires_at_unix` IS NULL OR `expires_at_unix` >= `created_at_unix`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_mail_attachments` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `mail_id` BIGINT UNSIGNED NOT NULL,
  `attachment_index` SMALLINT UNSIGNED NOT NULL,
  `kind` VARCHAR(12) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `item_id` INT UNSIGNED NOT NULL DEFAULT 0,
  `quantity` INT UNSIGNED NOT NULL DEFAULT 1,
  `attributes` JSON NULL,
  `claimed` TINYINT(1) NOT NULL DEFAULT 0,
  `claimed_at_unix` BIGINT UNSIGNED NULL,
  `claim_owner_character_id` SMALLINT UNSIGNED NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  PRIMARY KEY (`character_id`, `mail_id`, `attachment_index`),
  CONSTRAINT `fk_s9_mail_attachments_mail` FOREIGN KEY (`character_id`, `mail_id`)
    REFERENCES `s9_character_mails` (`character_id`, `mail_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_mail_attachments_kind` CHECK (`kind` IN ('item', 'gold', 'cera')),
  CONSTRAINT `ck_s9_mail_attachments_quantity` CHECK (`quantity` >= 1),
  CONSTRAINT `ck_s9_mail_attachments_flags` CHECK (`claimed` IN (0, 1)),
  CONSTRAINT `ck_s9_mail_attachments_revision` CHECK (`revision` >= 1),
  CONSTRAINT `ck_s9_mail_attachments_item` CHECK (`kind` <> 'item' OR `item_id` >= 1),
  CONSTRAINT `ck_s9_mail_attachments_attributes` CHECK (`attributes` IS NULL OR JSON_VALID(`attributes`))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
