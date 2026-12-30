-- B1 owns account credentials, cloud identity links, bans, roster capacity,
-- character identity metadata and character-name reservations. Character
-- gameplay state is deliberately absent here and belongs to B2-B7.

CREATE TABLE IF NOT EXISTS `s9_accounts` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `created_at_utc` DATETIME(6) NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  `password_hash` VARCHAR(255) CHARACTER SET ascii COLLATE ascii_bin NULL,
  `status` VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'active',
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  PRIMARY KEY (`account_id`),
  CONSTRAINT `ck_s9_accounts_status` CHECK (`status` IN ('active', 'disabled')),
  CONSTRAINT `ck_s9_accounts_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS `s9_cloud_identities` (
  `provider` VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `subject` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `linked_at_utc` DATETIME(6) NOT NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  PRIMARY KEY (`provider`, `subject`),
  KEY `ix_s9_cloud_identities_account` (`account_id`),
  CONSTRAINT `fk_s9_cloud_identities_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE RESTRICT,
  CONSTRAINT `ck_s9_cloud_identities_subject` CHECK (CHAR_LENGTH(`subject`) >= 1),
  CONSTRAINT `ck_s9_cloud_identities_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS `s9_account_bans` (
  `ban_id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `reason` VARCHAR(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `source` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `starts_at_utc` DATETIME(6) NOT NULL,
  `expires_at_utc` DATETIME(6) NULL,
  `created_at_utc` DATETIME(6) NOT NULL,
  `revoked_at_utc` DATETIME(6) NULL,
  PRIMARY KEY (`ban_id`),
  KEY `ix_s9_account_bans_active` (`account_id`, `revoked_at_utc`, `expires_at_utc`),
  CONSTRAINT `fk_s9_account_bans_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE RESTRICT,
  CONSTRAINT `ck_s9_account_bans_reason` CHECK (CHAR_LENGTH(`reason`) >= 1),
  CONSTRAINT `ck_s9_account_bans_expiry` CHECK (`expires_at_utc` IS NULL OR `expires_at_utc` > `starts_at_utc`),
  CONSTRAINT `ck_s9_account_bans_revoke` CHECK (`revoked_at_utc` IS NULL OR `revoked_at_utc` >= `starts_at_utc`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS `s9_account_roster` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `base_slots` TINYINT UNSIGNED NOT NULL DEFAULT 50,
  `extra_slots` TINYINT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`),
  CONSTRAINT `fk_s9_account_roster_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_account_roster_base` CHECK (`base_slots` BETWEEN 1 AND 50),
  CONSTRAINT `ck_s9_account_roster_extra` CHECK (`extra_slots` <= 68),
  CONSTRAINT `ck_s9_account_roster_total` CHECK (`base_slots` + `extra_slots` <= 100),
  CONSTRAINT `ck_s9_account_roster_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS `s9_characters` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `slot_index` TINYINT UNSIGNED NOT NULL,
  `name` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `job` SMALLINT UNSIGNED NOT NULL,
  `grow_type` TINYINT UNSIGNED NOT NULL DEFAULT 0,
  `level` SMALLINT UNSIGNED NOT NULL DEFAULT 1,
  `created_at_utc` DATETIME(6) NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  PRIMARY KEY (`character_id`),
  UNIQUE KEY `uq_s9_characters_account_slot` (`account_id`, `slot_index`),
  UNIQUE KEY `uq_s9_characters_account_character` (`account_id`, `character_id`),
  KEY `ix_s9_characters_account` (`account_id`),
  CONSTRAINT `fk_s9_characters_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE RESTRICT,
  CONSTRAINT `ck_s9_characters_id` CHECK (`character_id` BETWEEN 1 AND 65535),
  CONSTRAINT `ck_s9_characters_slot` CHECK (`slot_index` <= 99),
  CONSTRAINT `ck_s9_characters_level` CHECK (`level` >= 1),
  CONSTRAINT `ck_s9_characters_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- This registry is the single authority for both live names and former-name
-- reservations. A reservation is reusable only after expires_at_utc passes.
CREATE TABLE IF NOT EXISTS `s9_character_names` (
  `name_key` VARCHAR(512) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `display_name` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `state` VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `character_id` SMALLINT UNSIGNED NULL,
  `expires_at_utc` DATETIME(6) NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`name_key`),
  UNIQUE KEY `uq_s9_character_names_character` (`character_id`),
  KEY `ix_s9_character_names_expiry` (`state`, `expires_at_utc`),
  CONSTRAINT `fk_s9_character_names_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_names_state` CHECK (
    (`state` = 'active' AND `character_id` IS NOT NULL AND `expires_at_utc` IS NULL)
    OR (`state` = 'reserved' AND `character_id` IS NULL AND `expires_at_utc` IS NOT NULL)
  )
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- Append-only rename audit. Validity is always read from s9_character_names;
-- expires_at_utc here is a historical snapshot, not a second reservation clock.
CREATE TABLE IF NOT EXISTS `s9_former_character_names` (
  `history_id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
  `name_key` VARCHAR(512) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `former_name` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `reserved_at_utc` DATETIME(6) NOT NULL,
  `expires_at_utc` DATETIME(6) NOT NULL,
  `created_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`history_id`),
  KEY `ix_s9_former_character_names_lookup` (`name_key`, `created_at_utc`),
  KEY `ix_s9_former_character_names_character` (`character_id`),
  CONSTRAINT `fk_s9_former_character_names_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE RESTRICT,
  CONSTRAINT `ck_s9_former_character_names_expiry` CHECK (`expires_at_utc` > `reserved_at_utc`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS `s9_roster_orders` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`),
  CONSTRAINT `fk_s9_roster_orders_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_roster_orders_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- ordinary.position is the zero-based display rank; favorite.position is the
-- one-based favorite slot, matching the two legacy C295 namespaces.
CREATE TABLE IF NOT EXISTS `s9_roster_order_items` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `list_type` VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `position` SMALLINT UNSIGNED NOT NULL,
  `character_id` SMALLINT UNSIGNED NOT NULL,
  PRIMARY KEY (`account_id`, `list_type`, `position`),
  UNIQUE KEY `uq_s9_roster_order_items_character` (`account_id`, `character_id`),
  CONSTRAINT `fk_s9_roster_order_items_order` FOREIGN KEY (`account_id`)
    REFERENCES `s9_roster_orders` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `fk_s9_roster_order_items_character` FOREIGN KEY (`account_id`, `character_id`)
    REFERENCES `s9_characters` (`account_id`, `character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_roster_order_items_type` CHECK (`list_type` IN ('ordinary', 'favorite')),
  CONSTRAINT `ck_s9_roster_order_items_position` CHECK (`position` <= 100),
  CONSTRAINT `ck_s9_roster_order_items_favorite_slot` CHECK (`list_type` <> 'favorite' OR `position` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
