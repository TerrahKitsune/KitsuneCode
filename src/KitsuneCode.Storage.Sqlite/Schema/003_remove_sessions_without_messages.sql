-- A session in which no message was ever sent is not kept, whatever its title: removed once here, never listed afterwards.
DELETE FROM sessions
WHERE live_pid IS NULL
  AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.session_id = sessions.id);
