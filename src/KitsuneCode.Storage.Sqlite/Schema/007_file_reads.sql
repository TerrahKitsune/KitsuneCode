-- The files the model has read or written in a session and the modification time it saw, so a resumed session still counts them as read.
CREATE TABLE file_reads (
    session_id  TEXT NOT NULL REFERENCES sessions (id) ON DELETE CASCADE,
    path        TEXT NOT NULL,
    mtime_ticks INTEGER NOT NULL,
    PRIMARY KEY (session_id, path)
);
