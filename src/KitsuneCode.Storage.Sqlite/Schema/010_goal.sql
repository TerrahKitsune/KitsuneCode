-- The goal the session works towards until a reviewer says it holds (/goal), or null for a regular session.
ALTER TABLE sessions ADD COLUMN goal TEXT;
