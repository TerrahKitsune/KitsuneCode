-- The session's scheduled prompts (the model's wake-up and the user's loop) as JSON, or null for none.
ALTER TABLE sessions ADD COLUMN schedule TEXT;
