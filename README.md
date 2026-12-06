# Hugging Face Space keep-alive API

A .NET 10 Minimal API that logs in to Hugging Face, opens a configured Space page, then opens the Space app in a second page using origin-scoped HTTP Basic Auth.

## Environment variables

| Variable | Required | Description |
| --- | --- | --- |
| `API_SECRET_KEY` | Yes | Secret expected in the `X-Api-Key` request header. |
| `HF_USERNAME` | Yes | Hugging Face account username. |
| `HF_PASSWORD` | Yes | Hugging Face account password. |
| `HF_SPACE_URL` | Yes | Space page URL, such as `https://huggingface.co/spaces/AlexRaid/YoutubeStream`. |
| `APP_BASIC_USER` | Yes | HTTP Basic Auth username for the Space app. |
| `APP_BASIC_PASSWORD` | Yes | HTTP Basic Auth password for the Space app. |
| `STORAGE_STATE_PATH` | No | File path for saved Hugging Face browser storage state. |

The app's Basic Auth credentials are scoped to `https://alexraid-youtubestream.hf.space`. The service does not attempt to type into the browser's Basic Auth dialog.

## Run locally

Install the .NET 10 SDK, restore the project, and install Chromium for the Playwright package:

```sh
dotnet restore
pwsh bin/Debug/net10.0/playwright.ps1 install --with-deps chromium
dotnet run
```

Set the required environment variables before starting the app. For example, in PowerShell:

```powershell
$env:API_SECRET_KEY = "your-secret"
$env:HF_USERNAME = "your-hugging-face-username"
$env:HF_PASSWORD = "your-hugging-face-password"
$env:HF_SPACE_URL = "https://huggingface.co/spaces/AlexRaid/YoutubeStream"
$env:APP_BASIC_USER = "your-app-user"
$env:APP_BASIC_PASSWORD = "your-app-password"
$env:STORAGE_STATE_PATH = ".\state\huggingface.json"
dotnet run
```

## Docker

Build and run with the matching Playwright .NET image, which includes Chromium and its dependencies:

```sh
docker build -t huggingface-keepalive .
docker run --rm -p 8080:8080 \
  -e API_SECRET_KEY="your-secret" \
  -e HF_USERNAME="your-hugging-face-username" \
  -e HF_PASSWORD="your-hugging-face-password" \
  -e HF_SPACE_URL="https://huggingface.co/spaces/AlexRaid/YoutubeStream" \
  -e APP_BASIC_USER="your-app-user" \
  -e APP_BASIC_PASSWORD="your-app-password" \
  -e STORAGE_STATE_PATH="/state/huggingface.json" \
  -v "$(pwd)/state:/state" \
  huggingface-keepalive
```

## Trigger

```sh
curl -X POST https://host/trigger -H "X-Api-Key: <secret>"
```

`GET /health` returns `{"status":"ok"}` and `HEAD /health` returns an empty 200 response. `POST /trigger` starts the visit in the background and returns `202 Accepted` immediately so callers with short HTTP timeouts do not cancel the run. Invalid or missing API keys return 401 without launching Playwright; concurrent visits return 409. The background visit flow has a 90-second total timeout.
