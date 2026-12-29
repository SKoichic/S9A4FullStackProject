-- B0 infrastructure only. Business tables and data are introduced by later batches.
-- DDL is forward-only in MySQL; every statement is written to be replay-safe after a
-- failed migration attempt so that no partial B0 schema is recorded as applied.

CREATE TABLE IF NOT EXISTS `s9_schema_migrations` (
  `version` INT UNSIGNED NOT NULL,
  `name` VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `checksum` CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `applied_at_utc` DATETIME(6) NOT NULL,
  `execution_ms` INT UNSIGNED NOT NULL,
  PRIMARY KEY (`version`),
  UNIQUE KEY `uq_s9_schema_migrations_name` (`name`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_writer_leases` (
  `scope_key` VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `owner_id` CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `fencing_token` BIGINT UNSIGNED NOT NULL,
  `lease_until_utc` DATETIME(6) NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`scope_key`),
  CONSTRAINT `ck_s9_writer_leases_token` CHECK (`fencing_token` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_sequences` (
  `scope_key` VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `sequence_name` VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `next_value` BIGINT UNSIGNED NOT NULL,
  `max_value` BIGINT UNSIGNED NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`scope_key`, `sequence_name`),
  CONSTRAINT `ck_s9_sequences_next` CHECK (`next_value` >= 1),
  CONSTRAINT `ck_s9_sequences_max` CHECK (`max_value` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_receipts` (
  `scope_key` VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `operation_key` VARCHAR(191) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `request_hash` CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `result_json` MEDIUMTEXT NOT NULL,
  `created_at_utc` DATETIME(6) NOT NULL,
  `expires_at_utc` DATETIME(6) NULL,
  PRIMARY KEY (`scope_key`, `operation_key`),
  KEY `ix_s9_receipts_expiry` (`expires_at_utc`),
  CONSTRAINT `ck_s9_receipts_result` CHECK (JSON_VALID(`result_json`))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_outbox_messages` (
  `message_id` CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `origin_scope` VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `topic` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `dedupe_key` VARCHAR(191) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL,
  `payload_json` MEDIUMTEXT NOT NULL,
  `created_at_utc` DATETIME(6) NOT NULL,
  `available_at_utc` DATETIME(6) NOT NULL,
  `attempt_count` INT UNSIGNED NOT NULL DEFAULT 0,
  `lease_owner` CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL,
  `lease_token` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `lease_until_utc` DATETIME(6) NULL,
  `delivered_at_utc` DATETIME(6) NULL,
  `last_error` VARCHAR(512) NULL,
  PRIMARY KEY (`message_id`),
  UNIQUE KEY `uq_s9_outbox_origin_dedupe` (`origin_scope`, `dedupe_key`),
  KEY `ix_s9_outbox_dispatch` (`delivered_at_utc`, `available_at_utc`, `lease_until_utc`),
  CONSTRAINT `ck_s9_outbox_payload` CHECK (JSON_VALID(`payload_json`))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `s9_jobs` (
  `job_id` CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `job_type` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `dedupe_key` VARCHAR(191) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL,
  `payload_json` MEDIUMTEXT NOT NULL,
  `status` VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'pending',
  `created_at_utc` DATETIME(6) NOT NULL,
  `updated_at_utc` DATETIME(6) NOT NULL,
  `available_at_utc` DATETIME(6) NOT NULL,
  `attempt_count` INT UNSIGNED NOT NULL DEFAULT 0,
  `max_attempts` INT UNSIGNED NOT NULL,
  `lease_owner` CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL,
  `lease_token` BIGINT UNSIGNED NOT NULL DEFAULT 0,
  `lease_until_utc` DATETIME(6) NULL,
  `last_error` VARCHAR(512) NULL,
  `result_json` MEDIUMTEXT NULL,
  PRIMARY KEY (`job_id`),
  UNIQUE KEY `uq_s9_jobs_type_dedupe` (`job_type`, `dedupe_key`),
  KEY `ix_s9_jobs_claim` (`status`, `available_at_utc`, `lease_until_utc`),
  CONSTRAINT `ck_s9_jobs_status` CHECK (`status` IN ('pending', 'running', 'succeeded', 'failed', 'cancelled')),
  CONSTRAINT `ck_s9_jobs_payload` CHECK (JSON_VALID(`payload_json`)),
  CONSTRAINT `ck_s9_jobs_result` CHECK (`result_json` IS NULL OR JSON_VALID(`result_json`)),
  CONSTRAINT `ck_s9_jobs_max_attempts` CHECK (`max_attempts` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
