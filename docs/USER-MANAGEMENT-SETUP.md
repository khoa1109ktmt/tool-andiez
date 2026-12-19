# User Management Center — Supabase setup

This feature adds three account roles: `admin`, `vip`, and `user`.

For this rollout, ADMIN, VIP, and USER retain access to the same Windows Toolkit features. Only an active ADMIN can see or use the **Quản lý người dùng** menu. The app also checks the current role before loading or changing user data; Supabase RLS and the SECURITY DEFINER RPC independently enforce the permission.

## Apply the database migration

1. Open the Supabase project used by Windows Toolkit.
2. Open **SQL Editor** and create a new query.
3. Copy the complete contents of `database/supabase-user-management-migration.sql`.
4. Run it once and confirm that it completes successfully.
5. Do not add a Supabase `service_role` or secret key to the Windows application.

The migration:
- Adds VIP to the allowed profile roles without changing existing ADMIN/USER assignments.
- Adds `role_updated_at` for the management list.
- Keeps the existing `disabled` status as the storage value for BAN, preserving compatibility with the sign-in flow.
- Allows active admins to list all profiles.
- Removes direct client-side profile updates and routes changes through an admin-only RPC.
- Prevents an admin from demoting or banning themself and prevents the last active admin from being demoted or banned.

## First administrator

If the project does not yet have an active administrator, promote the intended account once in Supabase SQL Editor (replace the email):

```sql
update public.profiles
set role = 'admin', status = 'active', role_updated_at = now(), updated_at = now()
where lower(email) = lower('YOUR_ADMIN_EMAIL');
```

Do not promote an account unless you control it. Keep at least one active administrator.

## User Management actions

- **NÂNG VIP**: sets role to `vip`.
- **HẠ VỀ USER**: sets role to `user`.
- **BAN**: sets profile status to `disabled`; Windows Toolkit then refuses access after authentication.
- **UNBAN**: restores profile status to `active`.
- Existing accounts remain intact. New registrations continue to receive `user` by default.

BAN is enforced by Windows Toolkit's profile check; it does not delete the Supabase Auth identity. The client never contains a service-role key.
