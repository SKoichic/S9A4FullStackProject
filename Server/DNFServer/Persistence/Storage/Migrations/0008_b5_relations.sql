-- B5 social relations: guilds/members/applications, friends, account block list and marriage bonded pairs.

CREATE TABLE IF NOT EXISTS `s9_guilds` (
  `guild_id` INT UNSIGNED NOT NULL,
  `name_key` VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `name` VARCHAR(32) NOT NULL,
  `leader_character_id` SMALLINT UNSIGNED NOT NULL,
  `notice` VARCHAR(255) NOT NULL DEFAULT '',
  `join_mode` TINYINT UNSIGNED NOT NULL DEFAULT 0,
  `mark` INT UNSIGNED NOT NULL DEFAULT 1,
  `member_capacity` INT UNSIGNED NOT NULL DEFAULT 300,
  `cargo_capacity` INT UNSIGNED NOT NULL DEFAULT 8,
  `cargo_gold` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `created_at_utc` DATETIME(6) NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`guild_id`),
  UNIQUE KEY `uq_s9_guilds_name` (`name_key`),
  CONSTRAINT `ck_s9_guilds_capacity` CHECK (`member_capacity` BETWEEN 1 AND 300),
  CONSTRAINT `ck_s9_guilds_cargo` CHECK (`cargo_capacity` BETWEEN 8 AND 56 AND `cargo_gold` <= 2147483647),
  CONSTRAINT `ck_s9_guilds_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_guild_members` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `guild_id` INT UNSIGNED NOT NULL,
  `grade` VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'member',
  `contribution_week` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `contribution_week_key` INT UNSIGNED NOT NULL DEFAULT 0,
  `contribution_total` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `joined_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`),
  KEY `ix_s9_guild_members_guild` (`guild_id`),
  CONSTRAINT `fk_s9_guild_members_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `fk_s9_guild_members_guild` FOREIGN KEY (`guild_id`)
    REFERENCES `s9_guilds` (`guild_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_guild_members_grade` CHECK (`grade` IN ('master', 'officer', 'member')),
  CONSTRAINT `ck_s9_guild_members_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_guild_applications` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `guild_id` INT UNSIGNED NOT NULL,
  `message` VARCHAR(255) NOT NULL DEFAULT '',
  `created_at_unix` BIGINT UNSIGNED NOT NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  PRIMARY KEY (`character_id`),
  KEY `ix_s9_guild_applications_guild` (`guild_id`),
  CONSTRAINT `fk_s9_guild_applications_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `fk_s9_guild_applications_guild` FOREIGN KEY (`guild_id`)
    REFERENCES `s9_guilds` (`guild_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_guild_applications_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_guild_cargo_state` (
  `guild_id` INT UNSIGNED NOT NULL,
  `capacity` INT UNSIGNED NOT NULL DEFAULT 8,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`guild_id`),
  CONSTRAINT `fk_s9_guild_cargo_state_guild` FOREIGN KEY (`guild_id`)
    REFERENCES `s9_guilds` (`guild_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_guild_cargo_state_capacity` CHECK (`capacity` BETWEEN 8 AND 56),
  CONSTRAINT `ck_s9_guild_cargo_state_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_friends` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `friend_character_id` SMALLINT UNSIGNED NOT NULL,
  `created_at_unix` BIGINT UNSIGNED NOT NULL,
  PRIMARY KEY (`character_id`, `friend_character_id`),
  CONSTRAINT `fk_s9_character_friends_owner` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `fk_s9_character_friends_target` FOREIGN KEY (`friend_character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_friends_self` CHECK (`character_id` <> `friend_character_id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_account_blocks` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `blocked_account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `blocked_name` VARCHAR(64) NOT NULL,
  `group_name` VARCHAR(32) NOT NULL DEFAULT '',
  `note` VARCHAR(64) NOT NULL DEFAULT '',
  `created_at_unix` BIGINT UNSIGNED NOT NULL,
  PRIMARY KEY (`account_id`, `blocked_account_id`),
  CONSTRAINT `fk_s9_account_blocks_owner` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_account_blocks_self` CHECK (`account_id` <> `blocked_account_id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_marriage_records` (
  `marriage_id` BIGINT UNSIGNED NOT NULL,
  `context_id` INT UNSIGNED NOT NULL DEFAULT 0,
  `first_character_id` SMALLINT UNSIGNED NOT NULL,
  `second_character_id` SMALLINT UNSIGNED NOT NULL,
  `first_account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `second_account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `state` TINYINT UNSIGNED NOT NULL,
  `ring_level` TINYINT UNSIGNED NOT NULL DEFAULT 0,
  `married_at_unix` BIGINT UNSIGNED NULL,
  `created_at_unix` BIGINT UNSIGNED NOT NULL,
  `ended_at_unix` BIGINT UNSIGNED NULL,
  `last_wedding_at_unix` BIGINT UNSIGNED NULL,
  `aggregate` JSON NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`marriage_id`),
  KEY `ix_s9_marriage_records_first` (`first_character_id`),
  KEY `ix_s9_marriage_records_second` (`second_character_id`),
  CONSTRAINT `fk_s9_marriage_records_first` FOREIGN KEY (`first_character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `fk_s9_marriage_records_second` FOREIGN KEY (`second_character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_marriage_records_pair` CHECK (`first_character_id` <> `second_character_id`),
  CONSTRAINT `ck_s9_marriage_records_state` CHECK (`state` BETWEEN 0 AND 4),
  CONSTRAINT `ck_s9_marriage_records_ring` CHECK (`ring_level` <= 4),
  CONSTRAINT `ck_s9_marriage_records_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_marriage_active_members` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `marriage_id` BIGINT UNSIGNED NOT NULL,
  PRIMARY KEY (`character_id`),
  KEY `ix_s9_marriage_active_members_marriage` (`marriage_id`),
  CONSTRAINT `fk_s9_marriage_active_members_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `fk_s9_marriage_active_members_marriage` FOREIGN KEY (`marriage_id`)
    REFERENCES `s9_marriage_records` (`marriage_id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
