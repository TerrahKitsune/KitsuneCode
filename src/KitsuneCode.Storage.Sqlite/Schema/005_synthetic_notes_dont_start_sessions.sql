-- A synthetic note (such as the /cd one) is not a message sent: sessions holding only those and no title were
-- marked started by migration 004. They are empty sessions, removed once here.
DELETE FROM sessions
WHERE title = '' AND live_pid IS NULL
  AND EXISTS (SELECT 1 FROM messages m WHERE m.session_id = sessions.id)
  AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.session_id = sessions.id AND m.synthetic = 0);
UPDATE sessions SET started = 0
WHERE EXISTS (SELECT 1 FROM messages m WHERE m.session_id = sessions.id)
  AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.session_id = sessions.id AND m.synthetic = 0);
