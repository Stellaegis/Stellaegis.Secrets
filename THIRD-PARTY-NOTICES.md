# Third-party notices

Stellaegis.Secrets is licensed under the MIT License (see [LICENSE](LICENSE)).

Its packages contain no third-party code. They reference the packages below, which NuGet installs
alongside them, each under its own license.

| Component | Used by | License (SPDX) | Project |
| --- | --- | --- | --- |
| Stellaegis.Primitives, Stellaegis.Primitives.Hosting | `Stellaegis.Secrets` | MIT | <https://github.com/Stellaegis/Stellaegis.Primitives> |
| Stellaegis.Primitives.Data | `Stellaegis.Secrets.PostgreSQL`, `Stellaegis.Secrets.SqlServer` | MIT | <https://github.com/Stellaegis/Stellaegis.Primitives> |
| Stellaegis.Primitives.AspNetCore | `Stellaegis.Secrets.AspNetCore` | MIT | <https://github.com/Stellaegis/Stellaegis.Primitives> |
| Npgsql | `Stellaegis.Secrets.PostgreSQL` | PostgreSQL | <https://github.com/npgsql/npgsql> |
| Microsoft.Data.SqlClient | `Stellaegis.Secrets.SqlServer` | MIT | <https://github.com/dotnet/SqlClient> |
| System.Security.Cryptography.Pkcs | `Stellaegis.Secrets.SqlServer` (pinned above the version Microsoft.Data.SqlClient pulls in) | MIT | <https://github.com/dotnet/runtime> |
| Microsoft.Extensions.\*, ASP.NET Core | all packages | MIT | <https://github.com/dotnet> |

Test-only dependencies (xUnit, ASP.NET Core TestHost) are not part of any
package and are not listed here.
