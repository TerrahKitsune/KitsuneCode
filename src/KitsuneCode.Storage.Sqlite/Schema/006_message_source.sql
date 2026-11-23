-- Where a synthetic message came from (output limit, compaction, stop hook, working folder); null for older ones and user messages.
ALTER TABLE messages ADD COLUMN source TEXT;
