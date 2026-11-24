-- The sub-agent run a message belongs to: the parent's tool call id, plus "#<task index>" (e.g. call_abc#2). Null for the session's own messages.
ALTER TABLE messages ADD COLUMN subagent_id TEXT;
