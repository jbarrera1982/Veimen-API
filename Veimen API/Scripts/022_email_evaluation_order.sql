-- Orden manual de los casos del dataset de evaluación (email_evaluation_dataset.`order`).
-- El orden es por cliente: cada client_id numera sus casos activos desde 1. Los casos
-- borrados (deleted = 1) quedan con order = 0 y no participan de la numeración.
-- Requiere MySQL 8.0+ (ROW_NUMBER).
--
-- Versión sin SQL dinámico (PREPARE/IF) para evitar errores de parseo en clientes como
-- phpMyAdmin o DBeaver. Ejecutar paso a paso:
--   1) Consulta de comprobación: si devuelve 0, ejecutar el paso 2; si devuelve 1, omitirlo.
--   2) ALTER de la columna `order` (solo si el paso 1 devolvió 0).
--   3) Consulta de comprobación del índice: si devuelve 0, ejecutar el paso 4.
--   4) ALTER del índice (solo si el paso 3 devolvió 0).
--   5) Numeración inicial (se puede ejecutar más de una vez sin efectos adicionales).

-- Paso 1: comprobar la columna
SELECT COUNT(*) AS has_column
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND TABLE_NAME = 'email_evaluation_dataset'
  AND COLUMN_NAME = 'order';

-- Paso 2 (solo si has_column = 0)
ALTER TABLE email_evaluation_dataset ADD COLUMN `order` INT NOT NULL DEFAULT 0 AFTER client_id;

-- Paso 3: comprobar el índice
SELECT COUNT(*) AS has_index
FROM information_schema.STATISTICS
WHERE TABLE_SCHEMA = DATABASE()
  AND TABLE_NAME = 'email_evaluation_dataset'
  AND INDEX_NAME = 'idx_email_eval_client_order';

-- Paso 4 (solo si has_index = 0)
ALTER TABLE email_evaluation_dataset ADD INDEX idx_email_eval_client_order (client_id, deleted, `order`);

-- Paso 5: numeración inicial. Mantiene el orden que tenía el listado (escenario, luego más reciente).
UPDATE email_evaluation_dataset e
INNER JOIN (
    SELECT id,
           ROW_NUMBER() OVER (
               PARTITION BY client_id
               ORDER BY scenario ASC, created_at DESC, id DESC
           ) AS position
    FROM email_evaluation_dataset
    WHERE deleted = 0
) r ON r.id = e.id
SET e.`order` = r.position;
