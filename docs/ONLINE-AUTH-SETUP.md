# Windows Toolkit – Online Authentication Setup

## Architecture
- Supabase Auth handles email/password registration, sign-in, email confirmation and password recovery.
- Supabase PostgreSQL stores account profiles and roles.
- The desktop client uses only the Supabase Publishable key (or legacy anon key). Never embed the service_role/secret key.
- Remembered sessions are stored per Windows user and encrypted with Windows DPAPI.
- On every app launch, the refresh token is exchanged online and the profile is checked. If the server cannot be reached, the application does not open the toolkit.

## 1. Create the Supabase project
1. Create a project at https://supabase.com/.
2. Open SQL Editor and run \`database/supabase-auth-schema.sql\`.
3. In Project Settings → API, copy the Project URL and Publishable key (or legacy anon public key).
4. In Authentication → Providers → Email, enable Email provider.
5. For production, keep email confirmation enabled and configure SMTP/custom email delivery in Supabase Auth settings.
6. In Authentication → URL Configuration, configure the allowed redirect URL used by your password-reset flow if you later add a custom reset page.

## 2. Configure the Windows client
1. Run Windows Toolkit once. It creates:
   \`%LOCALAPPDATA%\\WindowsToolkit\\authsettings.json\`
2. Close the app and edit that file:
   - \`projectUrl\`: your Supabase Project URL, e.g. \`https://xxxx.supabase.co\`
   - \`publishableKey\`: the Publishable key, or legacy anon key.
3. Save and reopen the app.

The configuration contains public client values only. Do not put a service_role key or database password in this file.

## 3. Create the first administrator
1. Register your own account through the app and confirm your email.
2. Sign in once so the profile is created.
3. In Supabase SQL Editor, run:
   \`update public.profiles set role = 'admin' where email = 'YOUR_ADMIN_EMAIL';\`
4. The current first phase uses the database role for authorization. An in-app admin user-management screen can be added as a separate next phase.

## 4. Manage accounts
Disable:
\`update public.profiles set status = 'disabled' where email = 'USER_EMAIL';\`

Re-enable:
\`update public.profiles set status = 'active' where email = 'USER_EMAIL';\`

The client checks the profile on every launch. A disabled account is denied access even if its local session file remains.

## Security notes
- Passwords are sent only to Supabase Auth over HTTPS; they are not stored by this app.
- Refresh tokens are protected with Windows DPAPI for the current Windows user.
- Online authentication is mandatory. No offline grace period is implemented.
- The Supabase project owner must enable suitable email/SMTP settings before public rollout.
- The SQL schema intentionally does not allow normal users to edit their role or account status.
