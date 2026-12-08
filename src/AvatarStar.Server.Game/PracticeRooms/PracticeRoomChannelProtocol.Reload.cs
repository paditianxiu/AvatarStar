using AvatarStar.Server.Game.Resources;
using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomChannelProtocol
{
    private sealed record WeaponReload(PracticeRoomManager.ExplosionOwner Owner, byte Slot, long ItemId,
        long ReadyAt)
    {
        public bool Announced { get; set; }
    }

    private const int ShotReloadPairWindowMs = 200;
    private readonly object _weaponReloadLock = new();
    private readonly Dictionary<byte, WeaponReload> _weaponReloads = [];
    private readonly Dictionary<byte, WeaponReload> _readyOnWeaponSelect = [];
    private readonly HashSet<long> _weaponsFired = [];
    private readonly HashSet<long> _fullAfterReload = [];
    private (byte Slot, long ItemId, long At)? _automaticReloadReport;
    private bool _useCustomReloadAmmoSync;

    private bool TryBlockShotDuringReload(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        lock (_weaponReloadLock)
        {
            if (!TryGetWeaponReloadNoLock(item, out _)) return false;
            _automaticReloadReport = (item.Slot, item.ItemId, Environment.TickCount64);
            return true;
        }
    }

    private void RecordAcceptedWeaponShot(PracticeRoomManager.PracticeRoomSession room,
        PlayerStore.PlayerState.GameLoadoutItem item, PracticeRoomManager.ExplosionOwner? projectileOwner = null)
    {
        var automaticallyReloads = ResolveAmmoOneClipForClient(item) == 1 && CanReloadWeapon(item);
        lock (_weaponReloadLock)
        {
            _weaponsFired.Add(item.ItemId);
            _fullAfterReload.Remove(item.ItemId);
            _readyOnWeaponSelect.Remove(item.Slot);
            if (automaticallyReloads)
                _automaticReloadReport = (item.Slot, item.ItemId, Environment.TickCount64);
        }

        if (!automaticallyReloads) return;
        PracticeRoomManager.ExplosionOwner owner;
        if (projectileOwner is { } reportedOwner) owner = reportedOwner;
        else if (!_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out owner, out _)) return;

        // After the last round, a wheel switch can interrupt the client's slotless CS117.
        // Start the deadline on the actual shot so it does not depend on that notification.
        if (BeginWeaponReload(owner, item, "last-round") is { } reload)
            _ = FinishWeaponReloadAfterDelayAsync(reload);
    }

    private static bool CanReloadWeapon(PlayerStore.PlayerState.GameLoadoutItem item) =>
        item.ItemType == (byte)ShopItemDatabase.ItemType.Equipment &&
        !IsKnifeRearmGameEquipmentItem(item) && NormalizeGameEquipmentSubtype(item.Subtype) != 10;

    private PlayerStore.PlayerState.GameLoadoutItem? ResolveReloadRequestItem()
    {
        // The custom client issues reload for its selected weapon before switching.
        if (_useCustomReloadAmmoSync) return ResolveLocalLoadoutItem(ResolveCurrentReloadReadySlot());

        (byte Slot, long ItemId, long At)? report;
        lock (_weaponReloadLock)
        {
            report = _automaticReloadReport;
            _automaticReloadReport = null;
        }
        if (report is { } shot && Environment.TickCount64 - shot.At <= ShotReloadPairWindowMs &&
            ResolveLocalLoadoutItem(shot.Slot) is { } firedItem && firedItem.ItemId == shot.ItemId)
        {
            // Auto-reload and a rejected shot's trailing CS117 cannot create a new
            // deadline. Associate the notification with the original item even on switch.
            return firedItem;
        }
        return ResolveLocalLoadoutItem(ResolveCurrentReloadReadySlot());
    }

    private bool CanRefreshInitialAmmo(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        lock (_weaponReloadLock)
            return !_weaponsFired.Contains(item.ItemId) && !TryGetWeaponReloadNoLock(item, out _);
    }

    private bool IsReloadForCurrentItem(WeaponReload reload, PlayerStore.PlayerState.GameLoadoutItem item) =>
        reload.ItemId == item.ItemId && ReferenceEquals(reload.Owner.Room, _currentGameRoom) &&
        reload.Owner.Generation == reload.Owner.Room.Scores.Generation;

    private bool TryGetWeaponReloadNoLock(PlayerStore.PlayerState.GameLoadoutItem item,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WeaponReload? reload) =>
        _weaponReloads.TryGetValue(item.Slot, out reload) && IsReloadForCurrentItem(reload, item);

    private async Task SyncLocalWeaponSelectionAsync(byte selectedSlot, string trigger)
    {
        // The retail server echoes CS120 to the shooter as well as to spectators.
        await SendPacket128RemoteWeaponSlotAsync(_localGameUid, selectedSlot, trigger);
        if (_useCustomReloadAmmoSync || ResolveLocalLoadoutItem((byte)(selectedSlot + 1)) is not { } item) return;

        Task? sync = null;
        lock (_weaponReloadLock)
        {
            if (TryGetWeaponReloadNoLock(item, out _))
            {
                // SC117 carries only the actor. Only send it to the local actor after
                // confirming the selection so the reload plays on the reselected gun.
                sync = SendPacket117RemoteReloadActionAsync(_localGameUid);
            }
            else if (_readyOnWeaponSelect.Remove(item.Slot, out var ready) && IsReloadForCurrentItem(ready, item))
            {
                sync = SendPacket175GameReloadReadyAsync(item.Slot, "reload-ready-on-select");
            }
        }
        if (sync is not null) await sync;
    }

    private WeaponReload? BeginWeaponReload(PracticeRoomManager.ExplosionOwner owner,
        PlayerStore.PlayerState.GameLoadoutItem item, string trigger)
    {
        var duration = (int)Math.Ceiling(Math.Clamp(ResolveGameWeaponRuntimeStats(item).CoolDown, .1f, 10f) * 1000d);
        lock (_weaponReloadLock)
        {
            if (_fullAfterReload.Contains(item.ItemId) || TryGetWeaponReloadNoLock(item, out _)) return null;

            var reload = new WeaponReload(owner, item.Slot, item.ItemId, Environment.TickCount64 + duration);
            _weaponReloads[item.Slot] = reload;
            _readyOnWeaponSelect.Remove(item.Slot);
            Log.Information("Reload started uid={Uid} slot={Slot} weapon={Weapon} durationMs={Duration} trigger={Trigger}",
                owner.Uid, item.Slot, item.Resource, duration, trigger);
            return reload;
        }
    }

    private void ClearWeaponReloads()
    {
        lock (_weaponReloadLock)
        {
            _weaponReloads.Clear();
            _readyOnWeaponSelect.Clear();
            _weaponsFired.Clear();
            _fullAfterReload.Clear();
            _automaticReloadReport = null;
        }
    }

    private async Task FinishWeaponReloadAfterDelayAsync(WeaponReload reload)
    {
        try
        {
            while (reload.ReadyAt - Environment.TickCount64 is > 0 and var remaining)
                await Task.Delay((int)remaining);

            if (!_practiceRoomManager.IsExplosionOwnerCurrent(reload.Owner, this, requireAlive: true) ||
                ResolveLocalLoadoutItem(reload.Slot) is not { } item || !IsReloadForCurrentItem(reload, item)) return;

            Task ready;
            lock (_weaponReloadLock)
            {
                if (!ReferenceEquals(_weaponReloads.GetValueOrDefault(reload.Slot), reload)) return;
                // Queue the ready notification before reopening firing for this slot.
                if (!_useCustomReloadAmmoSync && ResolveCurrentReloadReadySlot() != reload.Slot)
                    _readyOnWeaponSelect[reload.Slot] = reload;
                ready = _useCustomReloadAmmoSync
                    ? SendPacket143GameLoadoutItemRefreshAsync(item, "reload-complete")
                    : SendPacket175GameReloadReadyAsync(reload.Slot, "reload-complete");
                _fullAfterReload.Add(reload.ItemId);
                _weaponReloads.Remove(reload.Slot);
            }
            await ready;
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
