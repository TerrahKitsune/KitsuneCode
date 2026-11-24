-- The session that started this one as a child (the session tools), or null for a session a person started.
ALTER TABLE sessions ADD COLUMN parent_id TEXT;
CREATE INDEX sessions_parent ON sessions (parent_id);
