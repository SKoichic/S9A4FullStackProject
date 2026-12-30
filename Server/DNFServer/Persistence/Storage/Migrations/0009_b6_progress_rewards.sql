-- B6 selection-time progress: fatigue day balance, duel record, account tutorial flags,
-- adventure group login day, daily/weekly counters and idempotent reward receipts.

CREATE TABLE IF NOT EXISTS `s9_character_fatigue` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `day_key` CHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `fatigue` INT UNSIGNED NOT NULL,
  `fatigue_limit` INT UNSIGNED NOT NULL DEFAULT 156,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`),
  CONSTRAINT `fk_s9_character_fatigue_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_fatigue_balance` CHECK (`fatigue` <= `fatigue_limit` AND `fatigue_limit` <= 65535),
  CONSTRAINT `ck_s9_character_fatigue_revision` CHECK (`revision` >= 1),
  CONSTRAINT `ck_s9_character_fatigue_day` CHECK (`day_key` REGEXP '^[0-9]{8}$')
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_duel_records` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `duel_grade` TINYINT UNSIGNED NOT NULL DEFAULT 20,
  `duel_win_point` INT UNSIGNED NOT NULL DEFAULT 5000,
  `duel_wins` INT UNSIGNED NOT NULL DEFAULT 100,
  `duel_losses` INT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`),
  CONSTRAINT `fk_s9_character_duel_records_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_duel_records_grade` CHECK (`duel_grade` <= 34),
  CONSTRAINT `ck_s9_character_duel_records_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_account_tutorial_flags` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `flag_key` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `enabled` TINYINT(1) NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`, `flag_key`),
  CONSTRAINT `fk_s9_account_tutorial_flags_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_account_tutorial_flags_enabled` CHECK (`enabled` IN (0, 1)),
  CONSTRAINT `ck_s9_account_tutorial_flags_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_adventure_groups` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `name` VARCHAR(32) NULL,
  `name_key` VARCHAR(32) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL,
  `level` INT UNSIGNED NOT NULL DEFAULT 1,
  `exp` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `login_days` INT UNSIGNED NOT NULL DEFAULT 0,
  `last_login_day` CHAR(8) CHARACTER SET ascii COLLATE ascii_bin NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `created_at_utc` DATETIME(6) NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`),
  UNIQUE KEY `uq_s9_adventure_groups_name_key` (`name_key`),
  CONSTRAINT `fk_s9_adventure_groups_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_adventure_groups_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_counters` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `counter_key` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `period_key` VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `used` INT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`, `counter_key`, `period_key`),
  CONSTRAINT `fk_s9_character_counters_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_counters_used` CHECK (`used` <= 1000000),
  CONSTRAINT `ck_s9_character_counters_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_reward_receipts` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `receipt_key` VARCHAR(96) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `payload_hash` CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `payload_json` JSON NOT NULL,
  `granted_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`, `receipt_key`),
  CONSTRAINT `fk_s9_character_reward_receipts_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
