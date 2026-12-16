-- Windows Toolkit account schema for Supabase PostgreSQL
-- Run this script once in Supabase SQL Editor.

create table if not exists public.profiles (
    id uuid primary key references auth.users(id) on delete cascade,
    email text not null,
    display_name text not null default '',
    role text not null default 'user' check (role in ('user', 'admin')),
    status text not null default 'active' check (status in ('active', 'disabled')),
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now()
);

create or replace function public.handle_new_toolkit_user()
returns trigger
language plpgsql
security definer
set search_path = public
as $$
begin
    insert into public.profiles (id, email, display_name)
    values (
        new.id,
        coalesce(new.email, ''),
        coalesce(new.raw_user_meta_data ->> 'display_name', '')
    )
    on conflict (id) do update
      set email = excluded.email;
    return new;
end;
$$;

drop trigger if exists on_auth_user_created_toolkit on auth.users;
create trigger on_auth_user_created_toolkit
after insert on auth.users
for each row execute procedure public.handle_new_toolkit_user();

-- Backfill accounts that were registered before this trigger was installed.
insert into public.profiles (id, email, display_name)
select
    id,
    coalesce(email, ''),
    coalesce(raw_user_meta_data ->> 'display_name', '')
from auth.users
on conflict (id) do update
set email = excluded.email;

create or replace function public.is_toolkit_admin()
returns boolean
language sql
stable
security definer
set search_path = public
as $$
    select exists (
        select 1 from public.profiles
        where id = auth.uid() and role = 'admin' and status = 'active'
    );
$$;

alter table public.profiles enable row level security;

drop policy if exists "Users can read their own active profile" on public.profiles;
create policy "Users can read their own active profile"
on public.profiles for select
to authenticated
using ((id = auth.uid() and status = 'active') or public.is_toolkit_admin());

drop policy if exists "Admins can update profiles" on public.profiles;
create policy "Admins can update profiles"
on public.profiles for update
to authenticated
using (public.is_toolkit_admin())
with check (public.is_toolkit_admin());

-- IMPORTANT:
-- 1. Do not expose the Supabase service_role/secret key in Windows Toolkit.
-- 2. Create the first administrator manually after registering your own account:
--    update public.profiles set role = 'admin' where email = 'YOUR_ADMIN_EMAIL';
-- 3. To disable an account:
--    update public.profiles set status = 'disabled' where email = 'USER_EMAIL';
-- 4. To re-enable an account:
--    update public.profiles set status = 'active' where email = 'USER_EMAIL';
