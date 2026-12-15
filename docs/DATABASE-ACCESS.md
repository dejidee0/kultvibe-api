# Database access: least privilege (Prompt 5, E2)

The API should not run as the database owner. If the API were compromised, the owner login could drop
tables, change permissions or read other databases on the server. The API needs to read and write rows. It does not need to change
the schema. Only migrations change the schema.

## The two logins

| Login | Used by | Rights | Config key |
| --- | --- | --- | --- |
| `kultvibe_app` (new) | the running API | `db_datareader`, `db_datawriter`, `EXECUTE` | `ConnectionStrings:DefaultConnection` |
| the current owner login | migrations at start-up only | `db_owner` (as today) | `ConnectionStrings:MigrationConnection` |

When `ConnectionStrings:MigrationConnection` is set, start-up applies pending migrations with that login
and then runs the app with `DefaultConnection`. When it is empty, start-up behaves exactly as before (one login does
both). `Database:MigrateOnStartup=false` skips migrations entirely, for when they are applied as a separate
deployment step.

## Does SmarterASP allow it?

SmarterASP's control panel creates one login per database ("Database User") and some plans allow extra
users per database. Check **Control Panel → Databases → MS SQL → (database) → Users**:

- **If you can add a user there**, add `kultvibe_app` with a long generated password, then connect once
  as the owner (SSMS, or the panel's web query tool) and run:

  ```sql
  -- Run in the KultVibe database, as the owner.
  ALTER ROLE db_datareader ADD MEMBER [kultvibe_app];
  ALTER ROLE db_datawriter ADD MEMBER [kultvibe_app];
  GRANT EXECUTE TO [kultvibe_app];
  -- Not granted: ALTER, CREATE TABLE, CONTROL, db_owner, db_ddladmin.
  ```

  Then in the production `appsettings.Production.json` (on the host, never in git):

  1. Copy the current `ConnectionStrings:DefaultConnection` value to `ConnectionStrings:MigrationConnection`.
  2. Change `DefaultConnection` to the same server and database with `User Id=kultvibe_app` and the new password.
  3. Recycle the site and check `/api/health` and the admin-only `/api/health/ready`.

- **If the panel only allows one user per database**, keep the single login for now. The panel's user
  is already limited to this one database, so other customers' databases are out of reach. Re-check this
  when hosting moves (the "before real money" list in `SECURITY.md`, D7), where a separate app login is
  standard.

## Rotating either password

Change it in the control panel, update the matching connection string in the host's
`appsettings.Production.json`, recycle the site, check `/api/health/ready`.
