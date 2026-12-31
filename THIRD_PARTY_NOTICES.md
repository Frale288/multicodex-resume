# Благодарности и сторонние компоненты

При разработке изучались следующие проекты. Особенно полезны были решения для чтения истории ошибок через SQLite, проверки занятого чата и отправки через Codex CLI в [codex-auto-resume-windows](https://github.com/songyb111-gachon/codex-auto-resume-windows). Некоторые SQL-запросы основаны на тех же подходах. Тексты лицензий сохранены в папке `licenses`.

| Проект | Лицензия |
|---|---|
| [songyb111-gachon/codex-auto-resume-windows](https://github.com/songyb111-gachon/codex-auto-resume-windows) | [MIT](licenses/songyb111-gachon.txt) |
| [progressrdx/codex-auto-resume](https://github.com/progressrdx/codex-auto-resume) | [MIT](licenses/progressrdx.txt) |
| [Awenforever/codex-autoresume](https://github.com/Awenforever/codex-autoresume) | [MIT](licenses/Awenforever.txt) |
| [Rigel-Prometheus/auto-resume-for-codex](https://github.com/Rigel-Prometheus/auto-resume-for-codex) | [MIT](licenses/Rigel-Prometheus.txt) |

## Компоненты сборки

- [Microsoft.Data.Sqlite и Microsoft.Data.Sqlite.Core 10.0.16](https://github.com/dotnet/efcore) · © Microsoft Corporation. All rights reserved. [MIT](licenses/Microsoft.Data.Sqlite.txt).
- [SQLitePCLRaw 2.1.14](https://github.com/ericsink/SQLitePCL.raw) · Copyright 2014–2024 SourceGear, LLC. [Apache License 2.0](licenses/Apache-2.0.txt). В сборку входят core, bundle_e_sqlite3, lib.e_sqlite3 и provider.e_sqlite3.
- [SQLite](https://sqlite.org/copyright.html) · public domain.
- [.NET](https://github.com/dotnet/runtime) · [MIT](licenses/dotnet-runtime.txt). Приложение использует установленный .NET Desktop Runtime.

Codex Desktop, Codex CLI и multi-codex-app устанавливаются отдельно. Эти программы не входят в дистрибутив.
