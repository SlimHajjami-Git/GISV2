-- 071 — Index des trajets par société et date de début (lenteur générale signalée sur TN, 27/12/2026).
--
-- Constat : la table trips (863 000 trajets, 166 Mo) n'avait d'index que sur "Id", "VehicleId" et
-- "DriverId". Or le tableau de bord filtre toujours par société et par date : trajets récents
-- (ORDER BY "StartTime" DESC LIMIT 20), kilomètres de la période, trajets du jour. Chacune de ces
-- requêtes relisait la table ENTIÈRE en parallèle sur 3 processus : 200 ms pour les 50 derniers
-- trajets de la plus grosse société, 285 ms pour ses kilomètres sur 30 jours (EXPLAIN ANALYZE, TN,
-- 27/12, table pourtant en cache). À environ 3 requêtes par seconde, trips représentait 99 % du
-- temps SQL de l'API (105 s sur 5 min) et 5 900 milliards de lignes lues depuis le début des
-- statistiques, 150 fois plus que la table suivante. C'est aussi ce qui bridait PostgreSQL à
-- sa limite de 2 cœurs.
--
-- Modèle : un index B-tree ("CompanyId", "StartTime"). Les filtres société + plage de dates le
-- lisent par intervalle, et le tri « plus récents d'abord » le parcourt à l'envers sans trier.
-- Il ne change aucun résultat, seulement le chemin de lecture.
--
-- CONCURRENTLY : les trajets continuent de s'écrire pendant la création (quelques secondes).
-- Ne peut pas s'exécuter dans une transaction : lancer tel quel via psql, sans -1.
-- Si la création échoue en cours de route, PostgreSQL laisse un index INVALIDE que IF NOT EXISTS
-- ne recréera pas : le constater par
--   SELECT indexrelid::regclass FROM pg_index WHERE NOT indisvalid;
-- et le faire retirer (DROP INDEX CONCURRENTLY, par Slim) avant de rejouer ce fichier.

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_trips_CompanyId_StartTime"
ON trips ("CompanyId", "StartTime");
