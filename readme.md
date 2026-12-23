# Puck Luck

[![CI](https://github.com/hazN/puck-luck/actions/workflows/ci.yml/badge.svg)](https://github.com/hazN/puck-luck/actions/workflows/ci.yml)

NHL analytics that finds players who are scoring more or less than they should be, based on their shot quality, their linemates and their own history. You can browse the numbers in a table or just ask an LLM agent about them.

### Try it: https://hazn.dev/puckluck/

I built this to work with real data from start to finish, and to learn how LLM agents, Terraform and AWS work by actually deploying something with them.

![Asking the agent if Vilardi is in a slump](docs/screenshots/agent.png)

## The idea

Expected goals (xG) says how many goals an average shooter would score on the same shots. My first version just did goals minus xG, and the top of the list was Caufield, Thompson and MacKinnon. That's not luck, they're just good at scoring.

So instead I compare each player to himself, using how he finished in past seasons. If he has a short history, he gets pulled toward the league average so a few lucky goals don't throw it off. Points work the same way, but the gap is split into three parts: his own shooting, his teammates' shooting, and how often he gets an assist.

## Does it work?

I picked the points model's settings on 2024-25, then tested it on 2025-26. The one exception is the finishing setting, which came from the goals model and had been checked on both seasons.

- **Points:** off by 5.20 per player on average, compared to 6.56 when using league averages. That's 20.8% better.
- **Luck evens out:** the 30 luckiest players of 2024-25 scored 11.6 fewer points per 82 games the next season. The 30 unluckiest scored 9.8 more.
- **What didn't work:** I tried modelling even strength and the power play separately and it came out slightly worse, so I kept the simpler model.

All the backtests, the bugs I ran into and the limitations are in [NOTES.md](NOTES.md).

## Features

- Leaders table for goals and points, with search and filters
- LLM agent that answers questions by calling the API, and shows what it looked up
- REST API for leaders, single players and player history
- Backtests that run the same SQL as the API
- Unit and integration tests, with CI through GitHub Actions
- Hosted on AWS, with the server set up through Terraform

## Tech Stack

**Data and model**
- PostgreSQL 16, with the model written as SQL functions
- Python (pandas, SQLAlchemy) for loading the data and running the backtests

**API**
- ASP.NET Core 8 minimal API with Dapper and Npgsql
- xUnit + Testcontainers for testing

**Agent**
- Python, with Google's Gemini and tool calling. No agent framework, I wanted to see how the loop works

**Hosting**
- AWS Lightsail, Terraform, Docker Compose, and Caddy for HTTPS
- GitHub Pages for the website

## How it fits together

```mermaid
flowchart LR
    CSV[MoneyPuck CSVs] --> DB[(PostgreSQL)]
    DB --> API
    API --> Agent
    Agent <--> Gemini
    Agent --> Site[Website]
    DB -->|JSON export| Site
```

The database, API and agent run in Docker on one AWS Lightsail server, with Caddy in front for HTTPS. I load and export the data on my PC, then copy the database to the server.

## Notes

- **The model lives in SQL:** the API, the backtests and the website all all get their numbers from the same functions.
- **The agent doesn't make up numbers from memory:** it's told to only use what the API returns. It can still get things wrong, so the page shows every lookup it made.
- **The table doesn't need the server:** it reads a JSON file, so if the server goes down only the chat stops working.
- **Only Caddy is open to the internet:** the database, API and agent only talk to each other inside Docker. Each one only gets the secrets it needs.
- **Limits so it can't be abused:** 20 questions a day and 5 a minute per visitor, plus a daily cap on Gemini usage to stay inside the free tier.
- **The agent found a bug for me:** I asked it about the power play and it said no players qualified. My ice time filter was checking power play minutes instead of total minutes, so those results had always been empty.

## API

| Endpoint | What it returns |
|---|---|
| `GET /health` | Whether the API is up |
| `GET /leaders` | Players furthest above or below expected. Takes `season`, `metric` (goals or points), `direction` (over or under), `situation`, `position` and `limit` |
| `GET /players` | One player's full stat line and gaps. Takes `name`, `season` and `situation` |
| `GET /players/history` | The same thing for every season. Takes `name` and `situation` |

It defaults to the latest season. Seasons go by the year they start, so 2025 means 2025-26.

## Setup

- Requires: Docker, Python 3.10+ and the .NET 8 SDK (only for the tests)
- The commands are for PowerShell on Windows

**Database and API**
1. Copy `.env.example` to `.env`, then set a database password and a Gemini key ([free from Google AI Studio](https://aistudio.google.com/))
2. `docker compose up -d --build`
3. Create the tables and functions. `schema.sql` drops the tables if they already exist, so only run it on a new database:
   ```powershell
   Get-Content schema.sql | docker compose exec -T db psql -U hockey -d hockey
   Get-ChildItem sql\*.sql | ForEach-Object { Get-Content $_ | docker compose exec -T db psql -U hockey -d hockey }
   ```

**Data**
1. Download the skater files from [MoneyPuck](https://moneypuck.com/data.htm) and save them as `data/raw/moneypuck_skaters_<year>.csv`
2. Load them:
   ```powershell
   python -m venv .venv; .venv\Scripts\activate; pip install -r requirements.txt
   python load_data.py
   ```

**Agent**
- `python agent\server.py`, then open http://localhost:8090

**Running tests**
- `dotnet test` (Docker has to be running, the tests start their own database)
- `python -m unittest discover agent`

**Server**
- `infra/main.tf` creates the Lightsail server, its IP, the firewall and a budget alert
- `docker-compose.prod.yml` adds the agent and Caddy on top of the normal compose file

## Credit

All the data comes from [MoneyPuck.com](https://moneypuck.com/data.htm), which is free for non-commercial use. Only the stats I calculate from it are published here.
