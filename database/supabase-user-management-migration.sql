-- Windows Toolkit: ADMIN / VIP / USER roles and secure admin user management.
-- Run once in Supabase SQL Editor. Existing accounts and statuses are preserved.

alter table public.profiles
    drop constraint if exists profiles_role_check;

alter table public.profiles
    add constraint profiles_role_check check (role in ('user', 'vip', 'admin'));

alter table public.profiles
    add column if not exists role_updated_at timestamptz not null default now();

-- Keep legacy disabled status for compatibility; the app displays it as BANNED.
-- Only admins may list every profile. Users can still read their own active profile.
drop policy if exists "Users can read their own active profile" on public.profiles;
create policy "Users can read their own active profile"
on public.profiles for select
to authenticated
using ((id = auth.uid() and status = 'active') or public.is_toolkit_admin());

-- Prevent direct profile edits from the desktop client. Mutations go through the
-- SECURITY DEFINER RPC below, which checks the caller and protects the last admin.
drop policy if exists "Admins can update profiles" on public.profiles;

create or replace function public.admin_manage_toolkit_user(
    p_target_user_id uuid,
    p_new_role text default null,
    p_new_status text default null
)
returns void
language plpgsql
security definer
set search_path = public, pg_temp
as $$
declare
    v_target public.profiles%rowtype;
    v_role text;
    v_status text;
    v_active_admins bigint;
begin
    -- Serialize admin changes so two simultaneous requests cannot remove the last admin.
    perform pg_advisory_xact_lock(hashtext('windows-toolkit-user-management'));

    if not public.is_toolkit_admin() then
        raise exception 'Chỉ ADMIN đang hoạt động mới được phép quản lý tài khoản.'
            using errcode = '42501';
    end if;

    if p_new_role is not null and p_new_role not in ('admin', 'vip', 'user') then
        raise exception 'Role không hợp lệ.' using errcode = '22023';
    end if;
    if p_new_status is not null and p_new_status not in ('active', 'disabled') then
        raise exception 'Trạng thái không hợp lệ.' using errcode = '22023';
    end if;
    if p_new_role is null and p_new_status is null then
        raise exception 'Không có thay đổi nào được yêu cầu.' using errcode = '22023';
    end if;

    select * into v_target
    from public.profiles
    where id = p_target_user_id
    for update;

    if not found then
        raise exception 'Không tìm thấy tài khoản.' using errcode = 'P0002';
    end if;

    v_role := coalesce(p_new_role, v_target.role);
    v_status := coalesce(p_new_status, v_target.status);

    if v_target.id = auth.uid()
       and (v_role <> 'admin' or v_status <> 'active') then
        raise exception 'Không thể tự hạ quyền hoặc tự khóa tài khoản ADMIN đang đăng nhập.'
            using errcode = '42501';
    end if;

    if v_target.role = 'admin' and v_target.status = 'active'
       and (v_role <> 'admin' or v_status <> 'active') then
        select count(*) into v_active_admins
        from public.profiles
        where role = 'admin' and status = 'active';
        if v_active_admins <= 1 then
            raise exception 'Không thể hạ quyền hoặc khóa ADMIN cuối cùng.'
                using errcode = '42501';
        end if;
    end if;

    update public.profiles
    set role = v_role,
        status = v_status,
        role_updated_at = case when v_role is distinct from v_target.role then now() else role_updated_at end,
        updated_at = now()
    where id = p_target_user_id;
end;
$$;

revoke all on function public.admin_manage_toolkit_user(uuid, text, text) from public;
grant execute on function public.admin_manage_toolkit_user(uuid, text, text) to authenticated;

-- New registrations remain USER by default. Existing ADMIN/USER assignments are unchanged.
