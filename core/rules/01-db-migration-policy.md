---
trigger: always_on
description: Database migration policy — DbUp only, EF Core for reads only, no EF migrations.
---

# Rule: Database Migration Policy
- Do NOT use Entity Framework (EF) Core for migrations. Ever.
- Use DbUp and plain `.sql` files in the `migrations/` folder (e.g. `001_create_extensions.sql`).
- EF Core is optional for read-only queries (`AsNoTracking()`); Dapper on a singleton `NpgsqlDataSource` is preferred for reads and required for critical-section writes (`WriteRepositories/`). Never call `SaveChanges()`.