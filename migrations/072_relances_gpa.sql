-- 072 — Règles de gestion des abonnements GPA (document validé du 29/12/2026, règles 3 à 6 et 9 à 17).
--
-- Constat : les rappels d'échéance n'étaient tracés que par la cloche du client. Un e-mail en échec
-- était perdu, l'équipe n'avait aucun historique, et rien ne portait une demande de restitution des
-- données ni la date de leur suppression.
--
-- subscription_messages : UNE LIGNE PAR DESTINATAIRE ET PAR MESSAGE (relance planifiée, confirmation ou
-- refus de paiement). dedup_key interdit d'envoyer deux fois la même relance pour la même échéance,
-- même avec deux pods. status : pending (à envoyer) | sent | failed (nouvel essai à next_attempt_at)
-- | cancelled (devenue caduque avant d'être partie : payé, étape suivante atteinte…).
-- Table CONSERVÉE par la suppression des données d'une société (CompanyDataResetPlanner) : c'est la
-- preuve que le client a été prévenu.
--
-- societes : demande de restitution reçue / traitée (une demande en cours interdit la suppression) et
-- date de suppression des données métier.
--
-- Ordre : à jouer AVANT le pod API qui mappe ces colonnes (sinon 42703 à la connexion). Aucune donnée
-- modifiée, rejouable sans effet.

ALTER TABLE societes ADD COLUMN IF NOT EXISTS data_restitution_requested_at timestamptz;
ALTER TABLE societes ADD COLUMN IF NOT EXISTS data_restitution_closed_at    timestamptz;
ALTER TABLE societes ADD COLUMN IF NOT EXISTS data_purged_at                timestamptz;

CREATE TABLE IF NOT EXISTS subscription_messages (
    id                    serial PRIMARY KEY,
    company_id            integer      NOT NULL REFERENCES societes(id) ON DELETE CASCADE,
    company_name          varchar(255) NOT NULL,
    user_id               integer      NOT NULL,
    recipient_email       varchar(255) NOT NULL,
    kind                  varchar(40)  NOT NULL,
    dedup_key             varchar(120) NOT NULL,
    -- Échéance du cycle concerné ; pour un paiement confirmé, la nouvelle échéance.
    cycle_expires_at      timestamptz,
    period_starts_at      timestamptz,
    subscription_order_id integer,
    subscription_status   varchar(30),
    status                varchar(20)  NOT NULL DEFAULT 'pending',
    attempts              integer      NOT NULL DEFAULT 0,
    next_attempt_at       timestamptz  NOT NULL DEFAULT now(),
    last_error            varchar(500),
    sent_at               timestamptz,
    created_at            timestamptz  NOT NULL DEFAULT now(),
    updated_at            timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ck_subscription_messages_status CHECK (status IN ('pending', 'sent', 'failed', 'cancelled'))
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_subscription_messages_dedup ON subscription_messages (dedup_key);
CREATE INDEX IF NOT EXISTS ix_subscription_messages_company ON subscription_messages (company_id, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_subscription_messages_due ON subscription_messages (next_attempt_at) WHERE status IN ('pending', 'failed');
