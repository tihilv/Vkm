# Google OAuth setup and live smoke test

This guide describes the single-account Gmail and primary Google Calendar integration.

## Google Cloud setup

1. In [Google Cloud Console](https://console.cloud.google.com/), create or select a project. Under **APIs & Services > Library**, enable both **Gmail API** and **Google Calendar API** in that project.
2. Configure the OAuth consent screen in **Google Auth platform** (or **APIs & Services > OAuth consent screen**): provide the required app name, support email, and developer contact details. Select the appropriate audience. For an external app in Testing, add the exact Google account you will use under **Audience > Test users**. An internal app is limited to eligible users in its Workspace organization.
3. Configure the intended read-only scopes under **Data Access**:
   - `https://www.googleapis.com/auth/gmail.readonly`
   - `https://www.googleapis.com/auth/calendar.readonly`

   Google may require verification for sensitive or restricted scopes when publishing. External apps in Testing can issue refresh tokens that expire after seven days, requiring renewed consent.
4. Under **Clients** or **APIs & Services > Credentials**, create an OAuth client ID of type **Desktop app** and download its JSON. Use the same Cloud project in which both APIs are enabled. Do not use a web application client.
5. On the Windows account that runs Vkm, create `%LOCALAPPDATA%\Vkm\Google` and copy the downloaded JSON there as `client_secret.json`. Keep it out of the repository and do not share or log its contents. The token file is `%LOCALAPPDATA%\Vkm\Google\tokens.dat`, protected with Windows DPAPI for the current user; it is separate from the client JSON and `options.store`.

## Sign-in, retry, and reset

Start Vkm and use its mail or calendar view. First use should open the system browser for Google sign-in and shared consent for both scopes. Select the configured test account and approve access; return to Vkm and allow time for background refresh. Consent warnings for an unverified testing app may appear; proceed only if you recognize the project and requested permissions.

After denial or an interactive sign-in failure, correct the cause and **restart Vkm** before retrying; repeated automatic prompts are suppressed for that session. For missing configuration, verify the path and desktop client JSON, restart, and try again. For an API-disabled or access-denied error, check the project, enabled APIs, audience and test user. Workspace administrator policies can also block access.

To reset the local authorization, close Vkm, delete `%LOCALAPPDATA%\Vkm\Google\tokens.dat` for the same Windows user, then restart Vkm and consent again. Keep `client_secret.json` unless replacing the OAuth client; if replacing it, install the new desktop JSON and also delete the old token file before restarting. Optionally revoke the app's access in your [Google Account third-party connections](https://myaccount.google.com/connections); revocation affects the Google grant as well as local reuse. Deleting the local token alone does not revoke Google's grant. Never delete or commit token files as a substitute for protecting them.

## Live smoke test

Run with network access and a disposable or suitable test account. The existing views may aggregate other providers, so isolate Google or account for Outlook and other services when comparing results.

1. In Gmail, place a known number of unread **messages** in the inbox, including multiple unread messages in one conversation if possible. In the account's primary calendar, create a near-future timed event, an all-day event, and a recurring event with an instance in the displayed interval.
2. Start Vkm, complete browser consent, and wait for background polling. Verify the mail view reports the inbox unread message count (not conversation count) and activating mail opens Gmail. Verify the calendar view shows the expected upcoming primary-calendar events, including the recurring instance, and selecting a Google event opens that event in the browser.
3. Close and restart Vkm as the same Windows user. Verify data returns without another consent prompt and the protected token file exists at the confirmed implementation path. A refresh-token expiry or revocation can legitimately require reauthorization.
4. Deny consent after a reset and verify the app remains usable without repeated browser prompts. Restart, grant consent, and verify recovery. Also test a missing client JSON and a disabled API; restore each setting afterward. Unavailable mail or an empty calendar is not by itself proof of a successful API call.
5. Reset the token as above and confirm the next use requests consent again. Remove the test events and restore the inbox state when finished.

Google all-day event dates use an **exclusive end**: an event shown on May 1 only has start date `2026-05-01` and end date `2026-05-02`. An event covering May 1 through May 3 ends at `2026-05-04`; the end date is not an additional displayed day. Check events near local midnight and interval boundaries against Google Calendar, accounting for the calendar and Windows time zones.