-- B2/B3 remainder: character pet instances share the B3 item-like global instance space.

CREATE TABLE IF NOT EXISTS `s9_character_pets` (
  `instance_id` BIGINT UNSIGNED NOT NULL,
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `slot_index` INT UNSIGNED NOT NULL,
  `pet_id` INT UNSIGNED NOT NULL,
  `level` SMALLINT UNSIGNED NOT NULL DEFAULT 1,
  `exp` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `attributes` JSON NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `created_at_utc` DATETIME(6) NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`instance_id`),
  UNIQUE KEY `uq_s9_character_pets_slot` (`character_id`, `slot_index`),
  KEY `ix_s9_character_pets_character` (`character_id`),
  CONSTRAINT `fk_s9_character_pets_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_pets_pet` CHECK (`pet_id` >= 1),
  CONSTRAINT `ck_s9_character_pets_level` CHECK (`level` BETWEEN 1 AND 200),
  CONSTRAINT `ck_s9_character_pets_slot` CHECK (`slot_index` <= 1023),
  CONSTRAINT `ck_s9_character_pets_revision` CHECK (`revision` >= 1),
  CONSTRAINT `ck_s9_character_pets_attributes` CHECK (`attributes` IS NULL OR JSON_VALID(`attributes`))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
