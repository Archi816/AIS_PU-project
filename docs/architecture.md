# Architecture and backend

## Services

```text
Browser ── same-origin HTTP ──> nginx frontend ── /api/* ──> ASP.NET Core backend
                                                        ├── Core database
                                                        ├── Ops database
                                                        └── Python AI service ──> model provider
```

The browser only reaches the frontend. nginx serves the static UI and forwards `/api/*` to the backend, preserving the original host and forwarded protocol. This keeps session cookies and origin checks on one site; the backend and AI service should not be exposed as public browser endpoints.

## Backend responsibilities

`backend/` is an ASP.NET Core API. It owns user sessions and role checks, equipment, bookings, repair requests, notifications, and business rules. The API is grouped under `/api` and includes authentication, dashboard, equipment, schedule, bookings, repairs, profile, and notifications routes.

Passwords are stored as PBKDF2-HMAC-SHA256 hashes. Login sessions use a random HttpOnly cookie; only its SHA-256 hash is stored in Core. State-changing API requests require the application header and same-origin validation. The frontend and backend set security headers; API responses are not cached.

`LifecycleWorker` runs periodically to expire sessions and pending bookings, reconcile equipment and booking state, and process related notifications. `MailWorker` sends queued SMTP messages separately from the booking operation, so mail delivery failures do not undo a booking.

## AI request flow

The backend checks the authenticated user's access before invoking AI analysis. It sends the equipment inventory number and repair description to the Python service using a private `X-Service-Key`. AI errors are recorded as a result for the repair request; they do not prevent normal repair workflows. The admin can request analysis again manually.

The AI report is preliminary and must be reviewed by a technician. See [AI service](ai.md) for retrieval behavior and limitations.

## Local and production topology

`docker-compose.local.yml` starts the frontend and backend with SQLite for local development. The Python AI service is started separately when needed. The root `docker-compose.yml` includes frontend, backend, and AI service definitions; configure the production credentials before using it. The frontend is the only service published by the compose configuration.

See [configuration and deployment](deployment.md) and [database notes](databases.md) before operating a shared instance.
