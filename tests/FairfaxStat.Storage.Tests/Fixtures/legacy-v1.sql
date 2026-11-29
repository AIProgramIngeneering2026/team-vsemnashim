CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
INSERT INTO schema_migrations(version) VALUES (1);

CREATE TABLE jobs (
    id TEXT PRIMARY KEY NOT NULL,
    operation TEXT NOT NULL,
    parameters TEXT NOT NULL,
    versions TEXT NOT NULL,
    state TEXT NOT NULL CHECK (state IN ('Queued', 'Running', 'RetryWait', 'Succeeded', 'Failed')),
    attempts INTEGER NOT NULL CHECK (attempts BETWEEN 0 AND 3),
    created_ticks INTEGER NOT NULL,
    updated_ticks INTEGER NOT NULL,
    finished_ticks INTEGER,
    next_attempt_ticks INTEGER,
    run_token TEXT,
    deadline_ticks INTEGER,
    lease_ticks INTEGER,
    error TEXT,
    last_error TEXT
);

CREATE INDEX jobs_queue ON jobs(state, created_ticks);
CREATE UNIQUE INDEX jobs_one_worker ON jobs(state) WHERE state = 'Running';

CREATE TABLE submissions (
    owner_hash TEXT NOT NULL,
    request_key TEXT NOT NULL,
    job_id TEXT NOT NULL UNIQUE REFERENCES jobs(id),
    PRIMARY KEY (owner_hash, request_key)
);

CREATE TABLE job_artifacts (
    job_id TEXT PRIMARY KEY NOT NULL REFERENCES jobs(id),
    snapshot TEXT NOT NULL,
    report TEXT NOT NULL
);
