<p align="center">
  <img src="docs/assets/logo.svg" alt="LEMS" width="112">
</p>

# Lab Equipment Management System

LEMS is a web application for managing laboratory equipment, student bookings, and repair requests. It includes separate student and administrator workflows, optional AI-generated preliminary maintenance reports, and synthetic demand forecasts.

**Live application:** [lems-myroweb.polandcentral.cloudapp.azure.com](https://lems-myroweb.polandcentral.cloudapp.azure.com/)

## Features

- Browse equipment, check availability, and request a booking.
- Review, approve, and manage bookings and repair requests.
- Track notifications and optional booking email updates.
- Generate preliminary equipment reports with relevant documentation references and local demand forecasts.

## Run locally

Requirements: Docker Compose.

```bash
cp backend/.env.example backend/.env
docker compose -f docker-compose.local.yml up --build
```

Open [http://localhost:5000](http://localhost:5000). Local mode uses SQLite and includes demo accounts:

| Role | Email | Password |
|---|---|---|
| Admin | `admin@lems.local` | `Admin123!` |
| Student | `jan.novak@student.tuke.sk` | `Student123!` |

The AI service is optional and runs separately. Configure `ai-service/.env` from its example, start it, then initialize its demo catalog. See [AI service setup](docs/ai.md).

## Project layout

| Path | Responsibility |
|---|---|
| `frontend/` | Static web UI served by nginx; proxies API requests. |
| `backend/` | ASP.NET Core API, authentication, business rules, and background workers. |
| `ai-service/` | FastAPI maintenance reports, local demand forecasts, equipment catalog, and document retrieval. |
| `docs/` | Architecture, database, AI, and deployment notes. |

## Documentation

- [Architecture and backend](docs/architecture.md)
- [Databases and data model](docs/databases.md)
- [AI service and document retrieval](docs/ai.md)
- [Configuration and deployment](docs/deployment.md)

## Screenshots

![LEMS dashboard](docs/assets/dashboard.png)

See the interface and process diagrams in [`docs/assets/`](docs/assets/) and [`docs/presentation.pdf`](docs/presentation.pdf).
