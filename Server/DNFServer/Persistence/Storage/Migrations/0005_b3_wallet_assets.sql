-- B3 owns account/character wallets, containers, item instances, materials, skins and premium contracts.
-- Item instance IDs come from the B0 `b3.items/instance` sequence so character and account ownership share one ID space.

CREATE TABLE IF NOT EXISTS `s9_account_wallets` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `currency` VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `balance` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`, `currency`),
  CONSTRAINT `fk_s9_account_wallets_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_account_wallets_currency` CHECK (`currency` IN ('cera', 'happy_token')),
  CONSTRAINT `ck_s9_account_wallets_balance` CHECK (`balance` <= 2147483647),
  CONSTRAINT `ck_s9_account_wallets_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_wallets` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `currency` VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `balance` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`, `currency`),
  CONSTRAINT `fk_s9_character_wallets_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_wallets_currency` CHECK (`currency` IN ('gold')),
  CONSTRAINT `ck_s9_character_wallets_balance` CHECK (`balance` <= 2147483647),
  CONSTRAINT `ck_s9_character_wallets_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_containers` (
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `inventory_expansion_stage` TINYINT UNSIGNED NOT NULL DEFAULT 0,
  `avatar_expansion_stage` TINYINT UNSIGNED NOT NULL DEFAULT 0,
  `personal_cargo_expansion_stage` TINYINT UNSIGNED NOT NULL DEFAULT 16,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`character_id`),
  CONSTRAINT `fk_s9_character_containers_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_containers_stages` CHECK (`inventory_expansion_stage` <= 64
    AND `avatar_expansion_stage` <= 64 AND `personal_cargo_expansion_stage` <= 64),
  CONSTRAINT `ck_s9_character_containers_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_account_assets` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `cargo_capacity` SMALLINT UNSIGNED NOT NULL DEFAULT 240,
  `cargo_gold` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`),
  CONSTRAINT `fk_s9_account_assets_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_account_assets_capacity` CHECK (`cargo_capacity` BETWEEN 1 AND 65535),
  CONSTRAINT `ck_s9_account_assets_gold` CHECK (`cargo_gold` <= 2147483647),
  CONSTRAINT `ck_s9_account_assets_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_character_items` (
  `instance_id` BIGINT UNSIGNED NOT NULL,
  `character_id` SMALLINT UNSIGNED NOT NULL,
  `container` VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `slot_index` INT UNSIGNED NOT NULL,
  `item_id` INT UNSIGNED NOT NULL,
  `quantity` INT UNSIGNED NOT NULL DEFAULT 1,
  `attributes` JSON NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `created_at_utc` DATETIME(6) NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`instance_id`),
  UNIQUE KEY `uq_s9_character_items_slot` (`character_id`, `container`, `slot_index`),
  KEY `ix_s9_character_items_character` (`character_id`),
  CONSTRAINT `fk_s9_character_items_character` FOREIGN KEY (`character_id`)
    REFERENCES `s9_characters` (`character_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_character_items_container` CHECK (`container` IN ('equipment', 'inventory', 'avatar', 'personal_cargo')),
  CONSTRAINT `ck_s9_character_items_item` CHECK (`item_id` >= 1),
  CONSTRAINT `ck_s9_character_items_quantity` CHECK (`quantity` >= 1),
  CONSTRAINT `ck_s9_character_items_revision` CHECK (`revision` >= 1),
  CONSTRAINT `ck_s9_character_items_attributes` CHECK (`attributes` IS NULL OR JSON_VALID(`attributes`))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_account_items` (
  `instance_id` BIGINT UNSIGNED NOT NULL,
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `container` VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `slot_index` INT UNSIGNED NOT NULL,
  `item_id` INT UNSIGNED NOT NULL,
  `quantity` INT UNSIGNED NOT NULL DEFAULT 1,
  `attributes` JSON NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `created_at_utc` DATETIME(6) NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`instance_id`),
  UNIQUE KEY `uq_s9_account_items_slot` (`account_id`, `container`, `slot_index`),
  KEY `ix_s9_account_items_account` (`account_id`),
  CONSTRAINT `fk_s9_account_items_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_account_items_container` CHECK (`container` IN ('account_cargo')),
  CONSTRAINT `ck_s9_account_items_item` CHECK (`item_id` >= 1),
  CONSTRAINT `ck_s9_account_items_quantity` CHECK (`quantity` >= 1),
  CONSTRAINT `ck_s9_account_items_revision` CHECK (`revision` >= 1),
  CONSTRAINT `ck_s9_account_items_attributes` CHECK (`attributes` IS NULL OR JSON_VALID(`attributes`))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_account_materials` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `material_kind` VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `material_id` INT UNSIGNED NOT NULL,
  `quantity` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`, `material_kind`, `material_id`),
  CONSTRAINT `fk_s9_account_materials_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_account_materials_kind` CHECK (`material_kind` IN ('cube', 'soul', 'fixed')),
  CONSTRAINT `ck_s9_account_materials_quantity` CHECK (`quantity` <= 9223372036854775807),
  CONSTRAINT `ck_s9_account_materials_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_account_skins` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `skin_id` INT UNSIGNED NOT NULL,
  `expires_at_utc` DATETIME(6) NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`, `skin_id`),
  CONSTRAINT `fk_s9_account_skins_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_account_skins_id` CHECK (`skin_id` >= 1),
  CONSTRAINT `ck_s9_account_skins_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_premium_contracts` (
  `account_id` VARCHAR(190) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `contract_type` SMALLINT UNSIGNED NOT NULL,
  `expires_at_utc` DATETIME(6) NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`account_id`, `contract_type`),
  CONSTRAINT `fk_s9_premium_contracts_account` FOREIGN KEY (`account_id`)
    REFERENCES `s9_accounts` (`account_id`) ON DELETE CASCADE,
  CONSTRAINT `ck_s9_premium_contracts_type` CHECK (`contract_type` >= 1),
  CONSTRAINT `ck_s9_premium_contracts_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
