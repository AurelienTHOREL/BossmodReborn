"""Minimal FFLogs v2 GraphQL client. Stdlib only - no pip dependencies.

Auth: OAuth2 client-credentials flow (create a client at https://www.fflogs.com/api/clients).
The access token is cached on disk next to the report cache and refreshed when expired.
"""

# Copied from Tools/fflogs_positions/fflogs_client.py (proven stdlib client); keep in sync manually.

import base64
import contextlib
import json
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

TOKEN_URL = "https://www.fflogs.com/oauth/token"
API_URL = "https://www.fflogs.com/api/v2/client"


class FFLogsError(RuntimeError):
    pass


class FFLogsClient:
    def __init__(self, client_id: str, client_secret: str, cache_dir: Path, verbose: bool = False):
        if not client_id or not client_secret:
            raise FFLogsError(
                "missing FFLogs API credentials: set FFLOGS_CLIENT_ID / FFLOGS_CLIENT_SECRET "
                "(create a client at https://www.fflogs.com/api/clients)"
            )
        self.client_id = client_id
        self.client_secret = client_secret
        self.cache_dir = Path(cache_dir)
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        self.verbose = verbose
        self._token = None
        self._token_expiry = 0.0
        self.requests_made = 0

    # ---------------- auth ----------------

    def _token_cache_path(self) -> Path:
        return self.cache_dir / "token.json"

    def _get_token(self) -> str:
        now = time.time()
        if self._token and now < self._token_expiry - 60:
            return self._token
        # try disk cache first so repeated runs don't re-auth
        try:
            cached = json.loads(self._token_cache_path().read_text())
            if now < cached["expiry"] - 60:
                self._token = cached["token"]
                self._token_expiry = cached["expiry"]
                return self._token
        except (OSError, ValueError, KeyError):
            pass

        body = urllib.parse.urlencode({"grant_type": "client_credentials"}).encode()
        basic = base64.b64encode(f"{self.client_id}:{self.client_secret}".encode()).decode()
        req = urllib.request.Request(
            TOKEN_URL,
            data=body,
            headers={
                "Authorization": f"Basic {basic}",
                "Content-Type": "application/x-www-form-urlencoded",
            },
        )
        try:
            with urllib.request.urlopen(req, timeout=30) as resp:
                payload = json.loads(resp.read())
        except urllib.error.HTTPError as e:
            raise FFLogsError(f"token request failed: HTTP {e.code} {e.read()[:300]!r}") from e
        self._token = payload["access_token"]
        self._token_expiry = now + float(payload.get("expires_in", 3600))
        with contextlib.suppress(OSError):
            self._token_cache_path().write_text(
                json.dumps({"token": self._token, "expiry": self._token_expiry})
            )
        return self._token

    # ---------------- graphql ----------------

    def graphql(self, query: str, variables: dict | None = None, retries: int = 4) -> dict:
        """Run a GraphQL query, returning the `data` payload. Retries on 429/5xx with backoff."""
        body = json.dumps({"query": query, "variables": variables or {}}).encode()
        delay = 2.0
        for attempt in range(retries + 1):
            req = urllib.request.Request(
                API_URL,
                data=body,
                headers={
                    "Authorization": f"Bearer {self._get_token()}",
                    "Content-Type": "application/json",
                },
            )
            try:
                with urllib.request.urlopen(req, timeout=120) as resp:
                    payload = json.loads(resp.read())
                self.requests_made += 1
            except urllib.error.HTTPError as e:
                if e.code in (429, 500, 502, 503, 504) and attempt < retries:
                    wait = delay
                    if e.code == 429:
                        wait = max(wait, float(e.headers.get("Retry-After") or 0))
                    if self.verbose:
                        print(f"  HTTP {e.code}, retrying in {wait:.0f}s...")
                    time.sleep(wait)
                    delay *= 2
                    continue
                raise FFLogsError(f"API request failed: HTTP {e.code} {e.read()[:300]!r}") from e
            except (urllib.error.URLError, TimeoutError) as e:
                if attempt < retries:
                    time.sleep(delay)
                    delay *= 2
                    continue
                raise FFLogsError(f"API request failed: {e}") from e

            if payload.get("errors"):
                raise FFLogsError(f"GraphQL errors: {json.dumps(payload['errors'])[:800]}")
            return payload["data"]
        raise FFLogsError("unreachable")

    def rate_limit(self) -> dict:
        query = "{ rateLimitData { limitPerHour pointsSpentThisHour pointsResetIn } }"
        return self.graphql(query)["rateLimitData"]

    def wait_for_points(self, min_remaining: float = 100.0) -> None:
        """Sleep until the hourly points reset if we're about to exhaust the budget."""
        try:
            rl = self.rate_limit()
        except FFLogsError:
            return
        remaining = rl["limitPerHour"] - rl["pointsSpentThisHour"]
        if remaining < min_remaining:
            wait = rl["pointsResetIn"] + 10
            print(
                f"  rate limit nearly exhausted ({remaining:.0f} points left), "
                f"sleeping {wait}s until reset..."
            )
            time.sleep(wait)

    # ---------------- disk cache ----------------

    def cached(self, key: str, producer):
        """Fetch-through JSON disk cache; `key` becomes the file name."""
        path = self.cache_dir / f"{key}.json"
        if path.exists():
            try:
                return json.loads(path.read_text())
            except ValueError:
                pass
        value = producer()
        tmp = path.with_suffix(".tmp")
        tmp.write_text(json.dumps(value))
        tmp.replace(path)
        return value
