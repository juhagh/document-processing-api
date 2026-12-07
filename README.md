# Document Processing API
[![CI](https://github.com/juhagh/document-processing-api/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/juhagh/document-processing-api/actions/workflows/ci.yml)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet)](https://dotnet.microsoft.com)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-16-336791?logo=postgresql&logoColor=white)](https://www.postgresql.org)
[![RabbitMQ](https://img.shields.io/badge/RabbitMQ-3-FF6600?logo=rabbitmq&logoColor=white)](https://www.rabbitmq.com)
[![Docker](https://img.shields.io/badge/Docker-Compose-2496ED?logo=docker&logoColor=white)](https://www.docker.com)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

An event-driven ASP.NET Core backend that accepts document-analysis jobs through a Web API, stores job state in PostgreSQL, and processes jobs asynchronously through RabbitMQ and a background worker, with delayed retries and a dead-letter queue for jobs that keep failing.

## Highlights

- **Transactional outbox:** the job and its message are saved in one database transaction, so a broker outage can't leave a job stranded.
- **Idempotent consumer:** duplicate deliveries are detected from the job's state and acknowledged without reprocessing.
- **Delayed retries via a TTL retry queue:** failed jobs wait 2 seconds and go back to the main queue. RabbitMQ's `x-death` header tracks the retry count.
- **Dead-letter queue with publisher confirms:** messages that can't be processed are published to the DLQ with a reason header, and are acknowledged only after the broker confirms the copy.
- **Explicit job lifecycle:** domain-enforced state transitions (`Pending → Queued → Processing → Completed | Failed`).
- **Layered architecture:** API, Application, Domain, Infrastructure and Worker projects with clear boundaries.
- **Tested at every level:** domain, worker unit, API integration and end-to-end tests, with GitHub Actions CI.
- **Fully containerised:** one `docker compose up` starts PostgreSQL, RabbitMQ, the API and the worker.

In the current version, the API accepts **text input** rather than file uploads. A client submits a job, and the API saves the job and an outbox message in one transaction. A background publisher sends outbox messages to RabbitMQ, the worker processes the job asynchronously, and the client polls for status and results.

## Tech Stack

- .NET 10
- ASP.NET Core Web API
- Worker Service
- EF Core 10
- PostgreSQL
- RabbitMQ (RabbitMQ.Client 7)
- Docker / Docker Compose
- xUnit
- GitHub Actions

## Related Repositories

- [Document Processing UI](https://github.com/juhagh/document-processing-ui): React frontend

## Solution Structure

```text
src/
  DocumentProcessing.Api
  DocumentProcessing.Application
  DocumentProcessing.Domain
  DocumentProcessing.Infrastructure
  DocumentProcessing.Worker

tests/
  DocumentProcessing.Api.Tests
  DocumentProcessing.Domain.Tests
  DocumentProcessing.Worker.Tests
  DocumentProcessing.E2E.Tests

rabbitmq/
  definitions.json      # exchanges, queues and bindings, loaded on broker start
```

### Layer Responsibilities

- **DocumentProcessing.Api**
  HTTP endpoints, request/response contracts, the outbox publisher background service, and API wiring.

- **DocumentProcessing.Application**
  Use cases, DTOs, service abstractions, repository abstractions, and messaging abstractions.

- **DocumentProcessing.Domain**
  Core business model, job lifecycle rules, and domain invariants.

- **DocumentProcessing.Infrastructure**
  EF Core persistence, repository implementations, RabbitMQ publisher, and infrastructure registration.

- **DocumentProcessing.Worker**
  RabbitMQ consumer that loads jobs, runs the analysis, updates job state, and decides between retrying and dead-lettering when processing fails.

## Job Lifecycle

The core aggregate is `DocumentJob`.

A job starts in `Pending` and moves to `Queued` when the job and its outbox message are saved. The worker moves it to `Processing` and commits that before analysis starts, so clients can see it, including while a failing job is being retried. From `Processing`, the job becomes either `Completed` or `Failed`.

There is also a dispatch-failure path from `Queued` to `Failed`. The outbox publisher uses it when it can't publish the job message to RabbitMQ within its retry limit, so the job fails before the worker ever sees it.

Transition rules:

- `Pending` -> `Queued`
- `Queued` -> `Processing`
- `Processing` -> `Completed`
- `Processing` -> `Failed`
- `Queued` -> `Failed` for outbox dispatch failure

`Completed` and `Failed` are terminal states.

## API Endpoints

### Create a job

`POST /api/jobs`

Accepts text input and returns a queued job response.

### Get a job by id

`GET /api/jobs/{id}`

Returns the current status and any available analysis results.

### List jobs

`GET /api/jobs`

Returns jobs ordered by `SubmittedAtUtc`, newest first.

### Example Request

```json
{
  "inputText": "This is a test document.\nIt has multiple lines.\n"
}
```

### Example Response After Submission

```json
{
  "id": "c6147881-a3a7-41fb-97f7-f96d12e62e58",
  "status": "Queued",
  "inputText": "This is a test document.\nIt has multiple lines.\n",
  "submittedAtUtc": "2026-04-15T05:30:40.209483Z",
  "updatedAtUtc": "2026-04-15T05:30:40.283789Z",
  "completedAtUtc": null,
  "errorMessage": null,
  "wordCount": null,
  "characterCount": null,
  "lineCount": null,
  "keywordHits": null,
  "category": null,
  "summary": null
}
```

### Example Response After Processing

```json
{
  "id": "c6147881-a3a7-41fb-97f7-f96d12e62e58",
  "status": "Completed",
  "inputText": "This is a test document.\nIt has multiple lines.\n",
  "submittedAtUtc": "2026-04-15T05:30:40.209483Z",
  "updatedAtUtc": "2026-04-15T05:30:40.796823Z",
  "completedAtUtc": "2026-04-15T05:30:40.796823Z",
  "errorMessage": null,
  "wordCount": 9,
  "characterCount": 48,
  "lineCount": 2,
  "keywordHits": 0,
  "category": "General",
  "summary": "This is a test document.\nIt has multiple lines.\n"
}
```

### Processing Flow

1. The client submits a job to `POST /api/jobs`. The job starts in `Pending`.
2. The application marks the job as `Queued`.
3. The application saves the job and its outbox message in a single transaction.
4. The outbox publisher polls for unpublished messages, publishes them to RabbitMQ, and marks them as published.
5. The worker consumes the message and loads the job from PostgreSQL.
6. The worker marks the job as `Processing` and commits that before starting the analysis.
7. The worker runs the text analysis.
8. On success, the worker marks the job as `Completed`, commits, and acknowledges the message.
9. On failure, the message goes through the retry queue. After the final retry fails, the job is marked as `Failed` and the message is dead-lettered (see [Retries and Dead-Lettering](#retries-and-dead-lettering)).
10. The client retrieves job status with `GET /api/jobs/{id}` or `GET /api/jobs`.

### Analysis Output

**The worker currently produces:**
- word count
- character count
- line count
- keyword hit count
- default category
- truncated summary

**Notes**
- Line counting ignores trailing newline characters.
- `keywordHits` is currently a placeholder implementation.
- `category` is currently a simple default value.
- An input of exactly `TRIGGER_FAILURE` makes the analysis throw. The E2E tests use it to exercise the retry and dead-letter path.

## Running Locally

### Prerequisites

- [Docker Desktop](https://www.docker.com/products/docker-desktop/)

### Start the full stack

```bash
docker compose up -d --build
```

This starts all services:
- PostgreSQL
- RabbitMQ (with exchanges, queues and bindings loaded from `rabbitmq/definitions.json`)
- API (available at `http://localhost:8080`)
- Worker

Database migrations are applied automatically on API startup.

> RabbitMQ queue arguments (dead-letter exchange, TTL) can't be changed on an existing queue. After editing `rabbitmq/definitions.json`, recreate the broker's data with `docker compose down -v && docker compose up -d --build`.

### Submit a job

```bash
curl -X POST http://localhost:8080/api/jobs \
  -H "Content-Type: application/json" \
  -d '{"inputText": "Hello from the fully containerised stack!"}'
```

### Check job status

```bash
curl http://localhost:8080/api/jobs/{id}
```

### RabbitMQ Management UI

Available at `http://localhost:15672` using the credentials configured in `compose.yaml`.

### Inspect the dead-letter queue

```bash
curl -s -u document_user:document_password \
  -H "content-type: application/json" -X POST \
  -d '{"count":10,"ackmode":"ack_requeue_true","encoding":"auto"}' \
  http://localhost:15672/api/queues/document_processing/document-processing.jobs.dlq/get \
  | jq '.[] | {reason: .properties.headers["x-dead-letter-reason"], payload}'
```

### API Documentation

Interactive API documentation is available via Scalar at `http://localhost:8080/scalar/v1` when running locally.

### Running locally without Docker (development)

If you prefer to run the API and worker directly for faster iteration:

**1. Start infrastructure only**

```bash
docker compose up -d postgres rabbitmq
```

**2. Apply database migrations**

```bash
dotnet ef database update \
  --project src/DocumentProcessing.Infrastructure \
  --startup-project src/DocumentProcessing.Api
```

**3. Run the API and worker**

```bash
dotnet run --project src/DocumentProcessing.Api
dotnet run --project src/DocumentProcessing.Worker
```

## Testing

### Domain tests
- `DocumentJob` creation with valid input
- valid transitions
- invalid transitions
- guard clauses
- completion result mapping
- `OutboxMessage` creation and validation rules
- outbox publication/error rules

### API integration tests
- create job returns an accepted response
- get job by id returns the persisted job
- get job by id returns 404 when missing
- list jobs returns jobs ordered by submission time

> API integration tests require a running PostgreSQL instance.
> Start infrastructure with `docker compose up -d postgres rabbitmq` before running the full test suite locally.
> Domain and worker unit tests run without any infrastructure.

### Worker unit tests
- document analysis: single-line, multiline, trailing newline, Windows line endings, summary truncation and the fault-injection trigger
- `x-death` header parsing (`XDeathReader`):
  - finds the rejected count for the main queue even when a retry-queue entry comes first
  - ignores entries for other queues and other reasons
  - treats missing or null headers as "no retries yet"
  - rejects malformed headers (wrong types, negative counts, missing fields) so they can't cause unlimited retries

### E2E tests
- full job lifecycle from submission to completion
- full job lifecycle from submission to failure, through the retry queue, with the job ending in `Failed`

> E2E tests require the full stack to be running via `docker compose up`.

### Running the test suite

```bash
# Unit and integration tests
dotnet test --filter "Category!=E2E"

# E2E tests (requires docker compose up)
dotnet test --filter "Category=E2E"
```

## Continuous Integration

GitHub Actions runs on every push to `main` and on every pull request targeting `main`.

The workflow:
- restores dependencies
- builds the solution
- provisions PostgreSQL and RabbitMQ service containers
- applies EF Core migrations
- runs unit and integration tests

E2E tests are excluded from CI and are run against a local stack.

## Design Notes

### Outbox Pattern

Without an outbox, a failure between saving the job and publishing the message could leave a job stuck in `Queued` indefinitely.

With the outbox and a unit of work, the job and its outbox message are saved in one transaction. The outbox publisher then polls for unpublished messages and publishes them in batches.

A partial index on `outbox_messages` covering only unpublished messages keeps the publisher query fast as the table grows.

### Message Delivery Semantics

The outbox gives **at-least-once** delivery between the API and the worker. Because the same message can arrive more than once, the worker is an **idempotent consumer**: it loads the current job state before doing any work, and acknowledges messages for jobs that are already `Completed` or `Failed` without processing them again.

The project deliberately doesn't attempt exactly-once delivery. That would need distributed coordination that's out of scope here.

### Retries and Dead-Lettering

Failed jobs are retried after a delay rather than immediately, and messages that can't or shouldn't be processed end up in a dead-letter queue with a reason attached. All exchanges, queues and bindings are declared in `rabbitmq/definitions.json`.

| Component | Type | Purpose |
|---|---|---|
| `document-processing.jobs` | queue | Main work queue. Its dead-letter exchange is the retry exchange. |
| `document-processing.retry` | direct exchange | Receives messages the worker rejects for retry. |
| `document-processing.jobs.retry` | queue | Holds each message for 2 s (`x-message-ttl`), then sends it back to `jobs` through the default exchange. |
| `document-processing.dlx` | direct exchange | Receives messages the worker publishes to the DLQ. |
| `document-processing.jobs.dlq` | queue | Messages kept for inspection, each with an `x-dead-letter-reason` header. |

```text
API / outbox publisher
    │
    ▼
document-processing.jobs ◄──────────────────────────────┐
    │                                                   │ TTL expires (2 s)
    ▼                                                   │ via default exchange
DocumentJobConsumer                                     │
    │                                                   │
    ├── success ──► commit Completed, ack               │
    │                                                   │
    ├── processing failed, retries left                 │
    │     └── nack (requeue: false)                     │
    │           └──► document-processing.retry ──► document-processing.jobs.retry
    │
    ├── processing failed, no retries left
    │     └── commit Failed ──► publish to DLX (with confirm) ──► ack
    │
    └── poison message (malformed, job not found, unexpected status)
          └── publish to DLX (with confirm) ──► ack
                                   │
                                   ▼
                     document-processing.dlx
                                   │  routing key: document-processing-key
                                   ▼
                     document-processing.jobs.dlq
```

**How the retry count works.** Each time the worker rejects a message, RabbitMQ adds 1 to the count in the message's `x-death` header. The header has one entry per queue/reason pair, and after a pass through the retry queue the *first* entry belongs to the retry queue (`expired`), not the main queue. `XDeathReader` therefore looks for the `document-processing.jobs`/`rejected` entry specifically instead of reading the first entry. If the header is malformed, the message is dead-lettered rather than retried, so a corrupted header can't cause unlimited retries.

**When the retry decision is made.** The worker decides after a failure, not before an attempt: if the count is below `RabbitMq:MaxRetries`, it retries, and otherwise it fails the job. With the default of 3, a job gets 4 attempts in total over about 6 seconds before it's marked `Failed` with the last exception message.

**Why the worker publishes to the DLQ itself.** The main queue's dead-letter exchange is used for retries, so a plain `nack` always means "retry". When a message needs to go to the DLQ, the worker publishes a copy to `document-processing.dlx` with `mandatory: true` and publisher confirms enabled, and acknowledges the original only after the broker confirms the copy. If the copy can't be routed or is refused, the publish throws and the original isn't lost.

**Dead-letter reasons** (`x-dead-letter-reason` header):
- `Malformed ProcessDocumentJobMessage JSON`
- `Message is null`
- `Malformed x-death header`
- `Job not found`
- `Unexpected job status {status}`
- `Retry attempts exhausted`

**Safety net.** Any exception that escapes message handling (for example a failed DLQ publish or a database error while marking the job `Failed`) is caught at the top of the consumer, logged at `Critical`, and the message is sent to the retry queue instead of being left unacknowledged. On shutdown, in-flight messages are requeued without using up a retry.

### Auto-migration on Startup

The API applies pending EF Core migrations on startup, so the schema is always up to date when running through Docker Compose without manual steps.

## Known Limitations

This version deliberately keeps scope tight:
- text input only; no file upload yet
- no authentication or authorisation yet
- no pagination or filtering for job listing yet
- no endpoint to retry a `Failed` job
- retries use a fixed 2-second delay, not exponential backoff
- if the DLQ publish itself fails after a job has been marked `Failed`, the job state is still correct but the DLQ copy of the message is lost
- E2E tests run locally, not in CI

## Future Improvements

- JWT authentication and authorisation
- endpoint to retry `Failed` jobs
- exponential backoff (for example, several retry queues with increasing TTLs)
- E2E tests in CI against a Compose-based stack
- real file upload
- richer keyword analysis and categorisation
- pagination and filtering for job queries

## Why This Project Exists

I'm moving into .NET backend development from a senior integration and telecom engineering background. I built this project to work through the problems I used to see from the operations side of production systems: messages that get lost or delivered twice, failures that retry forever, and jobs stuck in an unknown state. It covers asynchronous workflows, messaging, persistence, background processing, lifecycle management and failure handling.

## License

MIT
