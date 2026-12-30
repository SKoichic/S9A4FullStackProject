-- B2 owns per-character growth, position, tutorial, skills, quests and versioned documents.
-- Character identity and the level projection remain owned by B1's s9_characters row and revision.

CREATE TABLE IF NOT EXISTS `s9_character_growth` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `exp` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`),
  CONSTRAINT `fk_s9_character_growth_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_growth_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_state` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `schema_version` TINYINT UNSIGNED NOT NULL DEFAULT 1,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `town_id` INT UNSIGNED NOT NULL DEFAULT 38,
  `area_id` INT UNSIGNED NOT NULL DEFAULT 0,
  `pos_x` INT NOT NULL DEFAULT 1677,
  `pos_y` INT NOT NULL DEFAULT 222,
  `tutorial_finished` TINYINT(1) NOT NULL DEFAULT 0,
  `sp_spent` INT UNSIGNED NOT NULL DEFAULT 0,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`),
  CONSTRAINT `fk_s9_character_state_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_state_version` CHECK (`schema_version` >= 1),
  CONSTRAINT `ck_s9_character_state_revision` CHECK (`revision` >= 1),
  CONSTRAINT `ck_s9_character_state_tutorial` CHECK (`tutorial_finished` IN (0, 1))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_skills` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `skill_set` VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'normal',
  `skill_id` INT UNSIGNED NOT NULL,
  `level` SMALLINT UNSIGNED NOT NULL,
  `slot_index` SMALLINT UNSIGNED NOT NULL,
  PRIMARY KEY (`character_id`, `skill_set`, `skill_id`),
  UNIQUE KEY `uq_s9_character_skills_slot` (`character_id`, `skill_set`, `slot_index`),
  CONSTRAINT `fk_s9_character_skills_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_skills_set` CHECK (`skill_set` IN ('normal', 'duel')),
  CONSTRAINT `ck_s9_character_skills_id` CHECK (`skill_id` >= 1),
  CONSTRAINT `ck_s9_character_skills_level` CHECK (`level` >= 1),
  CONSTRAINT `ck_s9_character_skills_slot` CHECK (`slot_index` <= 255)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_quests` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `quest_state` VARCHAR(12) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `quest_id` INT UNSIGNED NOT NULL,
  `position` INT UNSIGNED NOT NULL,
  PRIMARY KEY (`character_id`, `quest_state`, `quest_id`),
  UNIQUE KEY `uq_s9_character_quests_position` (`character_id`, `quest_state`, `position`),
  CONSTRAINT `fk_s9_character_quests_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_quests_state` CHECK (`quest_state` IN ('accepted', 'completed')),
  CONSTRAINT `ck_s9_character_quests_id` CHECK (`quest_id` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_documents` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `doc_key` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `format_version` INT UNSIGNED NOT NULL DEFAULT 1,
  `body` JSON NOT NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`, `doc_key`),
  CONSTRAINT `fk_s9_character_documents_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_documents_version` CHECK (`format_version` >= 1),
  CONSTRAINT `ck_s9_character_documents_revision` CHECK (`revision` >= 1),
  CONSTRAINT `ck_s9_character_documents_body` CHECK (JSON_VALID(`body`))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_account_documents` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `doc_key` VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `format_version` INT UNSIGNED NOT NULL DEFAULT 1,
  `body` JSON NOT NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`, `doc_key`),
  CONSTRAINT `fk_s9_account_documents_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_account_documents_version` CHECK (`format_version` >= 1),
  CONSTRAINT `ck_s9_account_documents_revision` CHECK (`revision` >= 1),
  CONSTRAINT `ck_s9_account_documents_body` CHECK (JSON_VALID(`body`))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
