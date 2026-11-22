CREATE TABLE sessions (
    id            TEXT PRIMARY KEY,
    folder        TEXT NOT NULL,
    folder_key    TEXT NOT NULL,
    title         TEXT NOT NULL DEFAULT '',
    created_at    TEXT NOT NULL,
    last_used_at  TEXT NOT NULL,
    last_agent    TEXT,
    last_model    TEXT,
    effort        TEXT,
    live_pid      INTEGER
);
CREATE INDEX sessions_folder ON sessions (folder_key, last_used_at);

CREATE TABLE agent_snapshots (
    hash  TEXT PRIMARY KEY,
    name  TEXT NOT NULL,
    json  TEXT NOT NULL
);

CREATE TABLE session_agents (
    session_id  TEXT NOT NULL REFERENCES sessions (id) ON DELETE CASCADE,
    hash        TEXT NOT NULL REFERENCES agent_snapshots (hash),
    PRIMARY KEY (session_id, hash)
);

CREATE TABLE messages (
    id            TEXT PRIMARY KEY,
    session_id    TEXT NOT NULL REFERENCES sessions (id) ON DELETE CASCADE,
    seq           INTEGER NOT NULL,
    role          TEXT NOT NULL,
    agent_hash    TEXT NOT NULL,
    model_name    TEXT NOT NULL,
    provider      TEXT NOT NULL,
    model_id      TEXT NOT NULL,
    created_at    TEXT NOT NULL,
    completed_at  TEXT,
    state         TEXT NOT NULL,
    synthetic     INTEGER NOT NULL DEFAULT 0,
    finish        TEXT,
    error         TEXT,
    UNIQUE (session_id, seq)
);

CREATE TABLE parts (
    id          TEXT PRIMARY KEY,
    message_id  TEXT NOT NULL REFERENCES messages (id) ON DELETE CASCADE,
    seq         INTEGER NOT NULL,
    kind        TEXT NOT NULL,
    text        TEXT NOT NULL DEFAULT '',
    data        TEXT
);
CREATE INDEX parts_message ON parts (message_id, seq);

CREATE TABLE usage (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    session_id          TEXT NOT NULL REFERENCES sessions (id) ON DELETE CASCADE,
    message_id          TEXT,
    model_name          TEXT NOT NULL,
    provider            TEXT NOT NULL,
    model_id            TEXT NOT NULL,
    agent_hash          TEXT NOT NULL,
    prompt_tokens       INTEGER NOT NULL,
    cached_tokens       INTEGER NOT NULL,
    output_tokens       INTEGER NOT NULL,
    reasoning_tokens    INTEGER,
    cache_write_tokens  INTEGER,
    finish              TEXT NOT NULL,
    duration_ms         INTEGER NOT NULL,
    ttft_ms             INTEGER,
    timings             TEXT,
    created_at          TEXT NOT NULL
);
CREATE INDEX usage_session ON usage (session_id, id);
