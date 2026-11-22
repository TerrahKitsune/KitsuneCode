ALTER TABLE usage ADD COLUMN purpose TEXT NOT NULL DEFAULT '';

-- Sessions with no messages and no title are not kept: removed once here, never listed afterwards.
DELETE FROM sessions
WHERE title = '' AND live_pid IS NULL
  AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.session_id = sessions.id);
