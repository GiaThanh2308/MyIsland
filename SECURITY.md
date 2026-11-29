# Security

MyIsland (Windows) accepts input from other programs on your computer: a local HTTP endpoint (`127.0.0.1:47821`, token required), a named pipe, and command line verbs. See [docs/notifications.md](docs/notifications.md). It also stores tokens in Windows Credential Manager.
