-- Reusable compare-and-swap revision for domain aggregates that do not own a
-- natural row revision. The row and the business mutation use the same MySQL
-- transaction; revision 0 means that the aggregate has not been created yet.

CREATE TABLE IF NOT EXISTS `s9_object_revisions` (
  `object_kind` VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  `object_key` VARCHAR(191) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  `revision` BIGINT UNSIGNED NOT NULL DEFAULT 1,
  `updated_at_utc` DATETIME(6) NOT NULL,
  PRIMARY KEY (`object_kind`, `object_key`),
  CONSTRAINT `ck_s9_object_revisions_revision` CHECK (`revision` >= 1)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
