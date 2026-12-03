# Configuration

The watchdog monitors default-branch pipelines in the selected GitLab groups. It reports a new failure on the next scan at Sev4. Failures aged 3 hours or more are Sev3, and those aged 8 hours or more are Sev2. Escalation updates the same incident. A successful pipeline automatically mitigates it. Also monitors stalled NugetNinja compliance per repository: Sev3 after 24 hours, upgrading the same incident to Sev2 after 7 days. A subsequent successful NugetNinja MR merge mitigates the repository’s incident, even when it replaces a deleted MR. Closing or deleting a request alone does not recover it. No repository CI changes are needed.

Run one replica with `GITLAB_URL`, `ALERTCENTER_URL`, `GITLAB_GROUPS` (comma-separated group paths), `GITLAB_ACCESS_TOKEN` and `ALERTCENTER_API_KEY`. Use a dedicated GitLab personal access token with `read_api` and `self_rotate`; it rotates daily. AlertCenter keys are managed separately.

Optionally set `PIPELINE_REFERENCE_URL` and `NINJA_REFERENCE_URL` to HTTP(S) runbook or reference documentation URLs (without embedded credentials, at most 2048 characters). When configured, new default-branch pipeline incidents and stalled NugetNinja incidents attach the respective URL as `ReferenceUrl` in AlertCenter.

Mount writable persistent storage at `/data` for UID 1654 (override with `TOKEN_DIRECTORY`). Saved tokens take precedence over the initial environment token. After an interrupted rotation, stop the service, supply a fresh token and remove `gitlab-token.json` before restarting. Pipeline history remains authoritative; the volume stores credentials only.
