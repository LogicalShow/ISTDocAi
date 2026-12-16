# ISTDocAi tools

All projects build together in `ISTDocAi.sln`. Run commands from the repository root.

| Tool | User | Guide |
|---|---|---|
| DevSetup | Developer workstation | [Developer setup](docs/DEV-SETUP-AR.md) |
| OperatorTool | IST operator: allowances, reports, models, Azure | [Operator guide](docs/OPERATOR-AR.md) |
| ServerSetup | IT on the IST DocAi server | [Server setup](docs/SERVER-SETUP-AR.md) |
| KitSetup | IT on the customer kit server | [Kit setup](docs/KIT-SETUP-AR.md) |

## Run and verify

DevSetup runs as administrator. OperatorTool runs as the current user. To launch from Visual Studio, open `ISTDocAi.sln`, select the tool as startup project, and press Ctrl+F5. Open Visual Studio as Administrator for DevSetup.

Double-click an executable, or run it without arguments in an interactive terminal, to open its numbered menu. Setup tools show help for redirected input with no arguments. Command-line arguments remain available. The setup menus mark steps that need an administrator with `*`.

| Tool | Menu order |
|---|---|
| KitSetup | Stop the kit site, run 1 for company AI tables (or give the DBA the SQL from 7), and start the site again. Run 2 to prepare and send the pairing code privately. For a self-signed test or internal deployment, compare thumbprints and run 8 if the kit server needs to trust the DocAi certificate. After ServerSetup 3 completes, wait one minute, then run 3 to activate and test Extract with AI. Use c to select a site folder IIS did not list, or 9 for CLI help. |
| ServerSetup | Build the package with 1, then take the package and identity PFX to the IST server. Run 2 to install, then 4 to check the service and its AI models, then 3 with the KitSetup pairing code. Use c to create or renew the identity PFX; the questions and the Azure code are the OperatorTool files, compiled into both tools. Use h for CLI help. |
| DevSetup | Close the kit solution and run 1 on the development computer. If the DocAi database is missing or incomplete, start ISTDocAi once with the ISTDocAiLocal profile, wait one minute, close it, and run 1 again. Use 9 for CLI help. |
| OperatorTool | Daily operations have no fixed order. Choose a task and provide the SQL connection when asked. Use 4 then 2 for a guided model upgrade, or 9 for CLI help. |

A new DocAi database gets its AI models from the service itself: `InitialModelSeeder` registers the models in `ISTDocAi.Infrastructure/Data/Seeders/DocAi/initial-models.json` when `dbo.ModelRegistry` is empty (setting `DocAi:InitialModels:Enabled`, default true). It writes names and mappings only; the models must exist on the configured Azure resource. ServerSetup 4 checks that with read-only, free requests. Later models are upgraded with OperatorTool.

Every setup action ends with a `NEXT STEP` block: the computer, the executable, the menu number and what to bring. A failed action stays on its own number. The finished sequence prints `SETUP COMPLETE`. Menus and texts share one table, `SetupFlow.Steps` in ISTDocAi.Provisioning.

Choose 0 to exit a main menu.

### SQL Server authentication

For a new SQL Server name in any tool, enter `.` or `localhost` for a local default instance, or `.\NAME` for a named instance. Names beginning or ending with `\` are refused. Saved settings and journals still load. ServerSetup `check` warns if the installed connection or journal ends with `\`. Correct the installed data source in `appsettings.Production.json` and recycle the application pool.

After the IIS application pool identity, ServerSetup asks **SQL connection for the DocAi service**. Press Enter or choose `1` to answer the SQL questions. The service defaults to Windows authentication through the pool identity. At the authentication question, choose `2` to enter a SQL login. For a remote SQL Server with Windows authentication, use a domain account for the IIS application pool.

Choose `2` at **SQL connection for the DocAi service** to paste a connection string. The text is visible as you paste or type. After Enter, the console masks the password value with `********`. If you give a SQL login without a password, setup asks for it at **DocAi SQL login password**.

Supported keys include SqlClient aliases for `Data Source` / `Server`, `Initial Catalog` / `Database`, `Integrated Security` / `Trusted_Connection`, `User ID`, `Password` / `PWD`, `TrustServerCertificate`, `Encrypt`, `MultiSubnetFailover`, `Connect Timeout`, `Application Name` and `Persist Security Info=False`. Supply a server, a database and either `Integrated Security=True` (or `SSPI`) or a `User ID`. The defaults are `Encrypt=Mandatory`, `TrustServerCertificate=False`, `MultiSubnetFailover=False` and a 15-second timeout. The timeout can be 1 to 300 seconds. `Encrypt=Strict` is supported. `Encrypt=False` is accepted with a warning because traffic can be unencrypted when SQL Server allows it.

All three tools show paste instructions before taking input. Copy the value on one line, optionally wrapped in single or double quotes. The parser decodes the five standard XML entities from Web.config and converts doubled backslashes in the server name from appsettings.json. Quote a password that contains a semicolon or equals sign, for example `Password="a;b"`.

After either SQL option, setup connects to `master` with the selected transport settings before asking for the identity PFX. For SQL authentication, setup asks for the password as soon as it knows the login if the paste omitted it, and reuses it for this run. Windows authentication tests the account running setup. A successful test reports whether the service database exists. SQL error `18456` for the service SQL login shows a note and allows setup to continue to the App-login step.

If the test fails, choose `1` (Enter) to change the SQL answers, `2` to continue with a warning, or `3` to cancel before the journal is written. With `install --connection-string ... --yes`, a failed test exits with code 2. Setup still verifies the service SQL login before starting IIS.

For a fresh install, you can also supply the connection string on the command line with the password omitted. If an installation journal exists, resume with `install`.

```powershell
ISTDocAi.ServerSetup.exe install --connection-string "Server=SQL01;Database=ISTDocAi;User ID=docai_service;Encrypt=True"
```

The **Your SQL connection for setup** prompt is separate and appears when setup first needs SQL access. Press Enter to use your Windows login, or choose `2` and enter a SQL login with `sysadmin` or `securityadmin` plus `dbcreator` for login provisioning. Setup uses the same transport settings for the service and administrative SQL connections.

The journal records the parsed settings. The service password is stored only in `ConnectionStrings:DefaultConnection` in the installed `appsettings.Production.json`. The installation folder grants access to SYSTEM, Administrators, and the application pool account. Setup credentials are held in memory for the run. The DBA handoff script has a password placeholder. The DBA must use the same service password you enter when you resume `install`. Setup verifies the service SQL login before starting IIS. If SQL Server rejects it, rerun `install` and enter the correct password.

With a SQL-authenticated service connection, `check` uses the installed connection to read active models. During `apply`, choose the service login, your Windows login, or the DBA handoff (the default).

OperatorTool defaults to Windows authentication. Pass `--sql-user NAME` with a SQL command and enter the password when prompted. When the menu asks for a SQL connection, press Enter for the existing questions or choose `2` to paste a connection string. Use `c` to change the selected connection. The pasted login and transport settings apply to the selected database for subsequent menu actions. OperatorTool keeps credentials in memory for the process.

### Company database tables

`ISTDocAi.KitSetup.exe database [--sql-server SERVER] [--database NAME] [--sql-user NAME]` uses the server and database from the kit's `Web.config` as prompt defaults. With `--yes`, unspecified SQL settings use those defaults without prompting. If you choose a different target, KitSetup warns that the kit site will use those tables only after `Web.config` points there.

By default, KitSetup uses the SQL login from `Web.config` if configured, or your Windows login otherwise. You can choose your Windows login or enter another SQL login. `--sql-user NAME` selects another SQL login. KitSetup always asks for that login's password, even with `--yes`, and never stores it. Table creation and the company identity check use the same chosen connection.

At the KitSetup database login question, choose `3` to paste a connection string if Web.config uses Windows authentication, or `4` if it specifies a SQL login. The pasted server, database, credentials and transport settings apply to both table creation and the company identity check.

OperatorTool SQL commands and KitSetup `database` accept `--connection-string "..."` with the password omitted. Use that flag by itself for the SQL connection options. Both tools test the login against `master` and report whether the database exists. On test failure, the menu offers `1` (Enter) to paste again or `2` to cancel. A connection test failure on the command line exits with code 2. OperatorTool `--generate-sql` uses the pasted server and database names without connecting or prompting for a password.

### HTTPS trust

ServerSetup install lists each HTTPS certificate's names, expiry, thumbprint and Local Computer trust. Development certificates are marked. A certificate that is untrusted, is a development certificate, or does not cover the requested host needs explicit confirmation before install proceeds.

ServerSetup `check` reports `HTTPS certificate: <subject> | trusted by this machine: yes/no | name matches <host>: yes/no` and `HTTPS certificate thumbprint (SHA-1): X | SHA-256: Y`. An untrusted certificate makes `check` return 2. The live health checks in install, update and identity renewal report the same trust warning and keep the administrator's live HTTP result as their health gate.

KitSetup `prepare` warns about HTTPS reachability, trust, host name and expiry and can proceed while DocAi is being set up. `activate` checks HTTPS before the catalog request. It refuses an untrusted, mismatched or expired certificate with exit code 2. `status` reports machine trust and name matching when the DocAi URL is known and warns if DocAi presents a different certificate from the one KitSetup recorded. For production DocAi servers that customers connect to, use a public CA certificate covering the URL's host. That setup needs no option 8. For a private CA, install its root in Local Computer > Trusted Root Certification Authorities on each kit server.

For test or internal deployments, run KitSetup **8) Trust the DocAi HTTPS certificate** as Administrator on the kit server after `prepare`. Compare the displayed SHA-1 thumbprint with ServerSetup **4) Health check** on the DocAi server before agreeing. KitSetup requires a valid, self-signed certificate that matches the DocAi host and cannot issue other certificates. It adds the public certificate to Local Computer > Trusted Root Certification Authorities, which makes it trusted machine-wide. After success, run `activate` if the kit is Prepared. If it is Active, open AI Usage or run `status`. AI Usage refreshes within a minute and needs no application pool recycle.

```text
ISTDocAi.KitSetup.exe trust-certificate [--site NAME | --path FOLDER --pool-account ACCOUNT] [--thumbprint SHA1HEX] [--yes]
ISTDocAi.KitSetup.exe trust-certificate --remove [--site NAME | --path FOLDER --pool-account ACCOUNT] [--yes]
```

For installation, `--yes` skips confirmation only with a matching `--thumbprint`. Spaces, colons, and letter case do not affect the comparison. If `status` warns that DocAi presents a different certificate, compare the new thumbprint with ServerSetup and run option 8 again. KitSetup asks whether to remove the previous recorded certificate. A matching `--thumbprint` with `--yes` confirms both actions. `--remove` clears the selected kit's recorded trust and removes that certificate from the machine store if KitSetup added it. That command accepts `--yes` to skip its confirmation. Kit calls can fail after removal unless the certificate is trusted another way.

### Database startup log

`database.initialization_failed` includes `exceptionType`, `sqlError` and `sqlState`. The SQL fields give the first SQL exception's number and state when present. Use them with `errorCode` to diagnose startup without exposing connection details.

| `sqlError` | Typical cause |
|---|---|
| `18456` | Login failed |
| `4060` | Cannot open the database |
| `26`, `-1`, `53`, `258` | Server unreachable or instance not found |
| `40` | Network error |
| `2`, `10061` | Connection refused or endpoint unavailable |

```powershell
dotnet run --project tools/src/ISTDocAi.DevSetup
dotnet run --project tools/src/ISTDocAi.OperatorTool -- --help
```

Runtime prompts still ask for product and kit paths. Developers receive docai-dev.pfx and docai-dev.json from Anter together; the PFX password arrives separately.
Use the SDK in global.json:

```powershell
dotnet restore ISTDocAi.sln --locked-mode
dotnet build ISTDocAi.sln -c Release --no-restore -warnaserror
dotnet test tools/tests/ISTDocAi.Tools.Tests -c Release --no-build --no-restore --filter 'TestCategory!=Sql&TestCategory!=Machine' --logger trx --results-directory TestResults/tools-ci
python .github/scripts/check-trx.py TestResults/tools-ci
```

## Publish

Set `ISTDocAi.Tools` as Startup Project and press F5/Ctrl+F5 for the publish-only menu. To debug a tool, set that tool project as Startup and press F5; DevSetup needs Visual Studio as Administrator.

```powershell
dotnet run --project tools/src/ISTDocAi.Tools
dotnet run --project tools/src/ISTDocAi.Tools -- publish all
dotnet run --project tools/src/ISTDocAi.Tools -- publish OperatorTool
```

Requires a repository checkout and the .NET SDK. Fixed outputs in `tools/publish/<Name>` are overwritten; close old executables first. All four runs sequentially, continues after failures, and prints a summary. The menu offers Open folder/Start it after success, or Open folder for all four. CLI has no prompts: 0 success, 1 failure/refused, 2 usage. Use `--help` for usage.

Raw commands for CI/IT:


Publish ServerSetup and KitSetup for delivery to servers. Use an administrator terminal for setup changes and ServerSetup `status`. Help and KitSetup's `database` and `status` commands run without elevation. If IIS discovery does not list the application, use `--path FOLDER` with `--pool-account ACCOUNT` to select it.

```powershell
dotnet publish tools/src/ISTDocAi.DevSetup -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o tools/publish/DevSetup
dotnet publish tools/src/ISTDocAi.OperatorTool -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o tools/publish/OperatorTool
dotnet publish tools/src/ISTDocAi.ServerSetup -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o tools/publish/ServerSetup
dotnet publish tools/src/ISTDocAi.KitSetup -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o tools/publish/KitSetup
```

Single-file publish writes its temporary lock under obj/ to preserve committed locks across SDK patches. Embedded SQL supports `--export-sql FOLDER`; OperatorTool statements embed Infrastructure SQL directly. Azure templates live in tools/azure/infra; regenerate main.json with Bicep after editing main.bicep. PDFsharp-MigraDoc stays pinned to 6.2.4. SQL/Machine categories require explicit external prerequisites and are excluded from ordinary CI.

OperatorTool: double-click the exe or press F5 with no arguments for the interactive menu. Submenus cover pages/balance, customer reports, IST reports, models, and setup/administration; 9 shows all CLI commands, c changes SQL connection, and 0 exits (or goes back within a submenu). Actions return to the same submenu. Reverse/document actions offer a numbered top-up picker with manual fallback; reversed grants can be reported but cannot be reversed again. Sensitive actions require lowercase `yes` (surrounding whitespace accepted). CLI validation and preview confirmations remain authoritative; command-line usage remains available.

Customer reports by local calendar date (read-only SQL; no kit secrets needed):

```text
pages statement --consumer CODE --from YYYY-MM-DD --to YYYY-MM-DD --time-zone egypt|saudi [--pdf FILE | --json] [--company-name NAME] [--force]
pages documents-by-date --consumer CODE --from YYYY-MM-DD --to YYYY-MM-DD --time-zone egypt|saudi [--csv FILE | --json] [--force]
```

Both accept `--sql-server SERVER --database DATABASE --trust-server-certificate`. Dates are inclusive, strictly `yyyy-MM-dd`, with at most 3660 calendar days (future dates allowed). Time zone is required every time: Egypt uses Cairo DST rules, Saudi Arabia uses Riyadh time. Boundaries are local midnight converted to a half-open UTC range; invalid midnight advances to the transition instant, ambiguous midnight chooses the earlier UTC instant. Statements show local and UTC periods, reconciled ledger balances, up to 1000 movements, and daily charged usage. Documents = charged processing runs. Reserved pages are excluded. CSV streams through a temporary file and replaces the destination only on success; JSON refuses more than 10000 documents and directs the operator to CSV. `--generate-sql`, `--grant-id`, and `--audience` are refused for these two commands. Omitting a file selects JSON.

For reports by date, choose 1) statement (PDF) or 2) documents (CSV) in the Customer reports menu. Both ask for the consumer, time zone, From, To (defaults to today in that zone), output file, then SQL connection if needed. Default files are `Documents\ISTDocAi\<consumer>-statement-<from>-to-<to>.pdf` or `<consumer>-documents-<from>-to-<to>.csv`.

The date reports and the priced statement show each document's file name. PDFs list the first 1000 documents; CSV has them all. `Not recorded` means an older kit sent the document without its name. A file uploaded again under another name keeps its first name. PDFs show `?` for emoji and for scripts that Arial lacks, such as Chinese. Top-up and service API reports have no file names.


### Azure cost per page (IST internal)

```text
report azure-cost --from YYYY-MM-DD --to YYYY-MM-DD --time-zone egypt|saudi [--consumer CODE] [--pdf FILE | --csv FILE | --json] [--force] [--sql-server SERVER --database DB --trust-server-certificate]
```

IST internal — do not send to the customer. Omit consumer for all customers. No audience or SQL-script option. Menu: IST reports → 1) Azure cost per page by dates (PDF or CSV), 2) IST internal report by top-up (PDF), 3) IST documents with Azure cost by top-up (CSV), 0) Back. The time zone is requested every time.

This is a PAYG list-price ESTIMATE; the Azure invoice is authoritative. Commitment tiers can exceed the estimate; discounts can differ. Charged cohorts use charge recording dates and ALL usage for the same consumer/job/run. Uncharged usage uses occurrence dates and excludes any run with a recorded charge at report time. Frozen costs are retained; missing prices are recovered by usage date when possible. Unresolved pages make per-page values incomplete (*); zero charged pages displays '-'. Totals divide total charged estimated cost by total charged pages. Current price list dates are effective dates, not retrieval timestamps; future prices are shown separately.


### Customer priced usage statement

```text
report customer-price --consumer CODE --from YYYY-MM-DD --to YYYY-MM-DD --time-zone egypt|saudi --price-per-page AMOUNT --currency EGP|USD|SAR [--pdf FILE | --csv FILE | --json] [--company-name NAME] [--force] [--sql-server SERVER] [--database DB] [--trust-server-certificate]
```

All six selection/rate options are required. The rate uses invariant decimal syntax, is greater than zero and at most 100000, with at most four decimal places. Currency is EGP, USD or SAR; each uses two decimals. Each charged processing run is priced separately and rounded to two decimals away from zero; totals and daily amounts sum those rounded lines. This is a usage statement at the entered rate, not a tax invoice. No output option prints JSON (maximum 10000 documents); PDF shows the first 1000 documents; CSV streams the full list with a TOTAL row. Company names use the existing customer-safe text rules.

Customer reports menu: 1 date statement PDF; 2 date documents CSV; 3 priced date statement PDF/CSV; 4 top-up statement PDF; 5 top-up documents CSV; 6 service API report; 0 Back. Choice 3 asks for consumer, time zone, dates, currency, rate, format, destination and connection. Zone and currency are selected every time.

### Azure price refresh visibility (read only)

`ISTDocAi.OperatorTool.exe prices show [--json] --sql-server SERVER --database ISTDocAi [--sql-user NAME] [--trust-server-certificate]`

Menu: **3) IST reports → 4) Azure prices (read only)**. Shows current/scheduled USD prices per 1000 pages, source, latest completed check, per-meter latest outcome, last update, and open warnings. No `--generate-sql` option. SELECT only; the tool never writes prices or history.

After setting/changing a connection, the main menu caches status once; showing Azure prices refreshes the cache. Refused/Failed runs warn until a later NoChange/Updated for that meter. A completed check older than 26 hours warns that the job is not running. Missing history, never-run jobs and reader errors produce no banner. The screen explains unavailable history or SELECT permission failure. The refresh job runs every 12 hours when enabled (disabled on dev machines); there is no percentage-change guard.

Azure cost reports include open/stale warnings in console output, bold PDF text under the estimate notice, JSON `priceCheckWarnings`, and a CSV metadata column joined with ` | `. Status is a separate read alongside the unchanged cost-query snapshot, so the status may be slightly newer than the costs.

Check https://prices.azure.com and the Azure pricing page. Investigate network/firewall/proxy, job deployment/enabling, permissions, or the displayed conflict. If a manual price is required, authorized DB staff can insert a future-dated row (example only; not executed by OperatorTool):

```sql
INSERT dbo.AzureMeterPrices(MeterCode, EffectiveFrom, PricePer1000, Currency, Source)
VALUES ('DI_CUSTOM_EXTRACT', '2099-01-01', 35.0000, 'USD', 'Manual price verified by operator');
```

Replace the example date with the intended **future UTC date** and verify the meter/price first. The job never overwrites an existing row. Older servers show `Price check history not available (service not updated yet)`; update the service/migrations through the normal deployment process.

For manual database changes, use a Windows or SQL login with `db_owner` access to the DocAi database.
