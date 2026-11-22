-- A session is kept once a message was ever sent in it, even if /clear later empties it.
ALTER TABLE sessions ADD COLUMN started INTEGER NOT NULL DEFAULT 0;
UPDATE sessions SET started = 1 WHERE EXISTS (SELECT 1 FROM messages m WHERE m.session_id = sessions.id);
