using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomChannelProtocol
{
    private sealed record WeaponReload(PracticeRoomManager.ExplosionOwner Owner, byte Slot, long ItemId,
        int DurationMs, long ReadyAt);

    private readonly object _weaponReloadLock = new();
    private readonly Dictionary<byte, WeaponReload> _weaponReloads = [];

    private bool IsWeaponReloading(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        lock (_weaponReloadLock)
            return _weaponReloads.TryGetValue(item.Slot, out var reload) && reload.ItemId == item.ItemId &&
                ReferenceEquals(reload.Owner.Room, _currentGameRoom) && reload.Owner.Generation == reload.Owner.Room.Scores.Generation;
    }

    private WeaponReload? BeginWeaponReload(PracticeRoomManager.ExplosionOwner owner,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var duration = (int)Math.Ceiling(Math.Clamp(ResolveGameWeaponRuntimeStats(item).CoolDown, .1f, 10f) * 1000d);
        lock (_weaponReloadLock)
        {
            if (_weaponReloads.TryGetValue(item.Slot, out var pending) && pending.Owner == owner && pending.ItemId == item.ItemId)
                return null;

            var reload = new WeaponReload(owner, item.Slot, item.ItemId, duration, Environment.TickCount64 + duration);
            _weaponReloads[item.Slot] = reload;
            return reload;
        }
    }

    private void ClearWeaponReloads()
    {
        lock (_weaponReloadLock) _weaponReloads.Clear();
    }

    private async Task FinishWeaponReloadAfterDelayAsync(WeaponReload reload)
    {
        try
        {
            while (reload.ReadyAt - Environment.TickCount64 is > 0 and var remaining)
                await Task.Delay((int)remaining);

            if (!ReferenceEquals(_currentGameRoom, reload.Owner.Room) ||
                !_practiceRoomManager.IsExplosionOwnerCurrent(reload.Owner, this, requireAlive: true) ||
                ResolveLocalLoadoutItem(reload.Slot) is not { } item || item.ItemId != reload.ItemId) return;

            Task refresh;
            lock (_weaponReloadLock)
            {
                if (!ReferenceEquals(_weaponReloads.GetValueOrDefault(reload.Slot), reload)) return;
                refresh = SendPacket143GameLoadoutItemRefreshAsync(item, "reload-complete");
                _weaponReloads.Remove(reload.Slot);
            }
            await refresh;
            Log.Information("Reload complete uid={Uid} slot={Slot} weapon={Weapon}", reload.Owner.Uid, reload.Slot, item.Resource);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Reload failed for {Remote} slot={Slot}", _remoteLabel, reload.Slot);
        }
        finally
        {
            lock (_weaponReloadLock)
            {
                if (ReferenceEquals(_weaponReloads.GetValueOrDefault(reload.Slot), reload))
                    _weaponReloads.Remove(reload.Slot);
            }
        }
    }
}
