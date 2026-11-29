# 2.3.2

- Accurately transfers local Codex read markers and sidebar sections from the SQLite state used by current desktop versions. Legacy JSON state is still supported. Cloud and remote unread markers remain scoped to their original accounts.
- A damaged history item in an inactive chat no longer blocks a switch when Codex's index still has the final turn status. The switcher does not edit chat history.
- Launches the registered Codex Store app directly through Windows, including when the Start menu lookup fails (issue #1).
- Restores the previous sign-in when Codex cannot launch for a new login and prevents a restored sign-in from being saved over another profile.

Windows installers are unsigned. Use the published SHA-256 checksums to verify downloads.
