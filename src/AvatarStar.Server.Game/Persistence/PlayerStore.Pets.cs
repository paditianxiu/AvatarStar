using System.Globalization;

namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        internal const int PetPageSize = 5;
        internal const int PetMaxSlots = 30;
        internal const int PetMaxGrade = 5;
        internal const int PetMaxSkillLevel = 5;
        internal const int PetSlotPrice = 5000;
        private const int PetRenamePrice = 1000;
        private const int PetPlacatePrice = 1000;
        private const int PetSkillPrice = 500;
        private const int PetUpgradeExp = 100;
        private const string PetFood = "pet_food01";
        private const string PetError = "error=\"msgbox_common_conditionkey_010\"";
        private const string PetMoneyError = "error=\"msgbox_common_not_enough_currency\"";
        internal const int PetHealIntervalMs = 5000;
        internal const int PetHealTicks = 4;
        internal const int PetHealCooldownMs = 25000;
        private static readonly int[] PetHealAmounts = [8, 10, 24, 32, 40];

        internal static int PetHealAmount(int level) => PetHealAmounts[level - 1];
        private static readonly PetShortcut[] DefaultPetShortcuts = Enumerable.Range(1, 5)
            .Select(slot => new PetShortcut(slot, 50, 0, false)).ToArray();
        private readonly List<PetSnapshot> _pets = [];
        private int _petSlots = PetPageSize;

        internal PetSnapshot? GetEquippedPet()
        {
            lock (_stateLock) return _pets.Find(pet => pet.Equipped);
        }

        internal string BuildPetCatalogue(int requestedPage)
        {
            lock (_stateLock)
            {
                var (page, pages) = PetPage(requestedPage, PetCatalogue.Species.Length);
                var entries = PetCatalogue.Species.Skip((page - 1) * PetPageSize).Take(PetPageSize).Select(pet =>
                    "{" + PetSpeciesFields(pet, PetSpecies.InitialGrade, 1) +
                    $",id=\"{pet.Sid}\",isOwn={PetFlag(_pets.Any(owned => owned.Sid == pet.Sid))}," +
                    $"price={{{{priceId={pet.PriceId},currency=1,price={PetSpecies.GoldPrice}}}}}}}");
                return $"page={page}\npages={pages}\npets={PetTable(entries)}";
            }
        }

        internal string BuildPetWarehouse(int requestedPage)
        {
            lock (_stateLock)
            {
                var (page, pages) = PetPage(requestedPage, _petSlots);
                var first = (page - 1) * PetPageSize + 1;
                // The client finds the active pet by scanning the returned records by absolute slot.
                var entries = _pets.Where(pet => pet.Equipped || pet.Seq >= first && pet.Seq < first + PetPageSize)
                    .OrderBy(pet => pet.Seq).Select(PetEntry);
                return $"page={page}\npages={pages}\nunlockedSlot={_petSlots}\npets={PetTable(entries)}\nfoodCost=1\n" +
                    $"renamePrice={PetPrice(PetRenamePrice)}\nexpandSlotPrice={PetPrice(PetSlotPrice)}\nMaxPetSlotNum={PetMaxSlots}";
            }
        }

        internal string BuyPet(int sid, int seq, int priceId)
        {
            lock (_stateLock)
            {
                var species = PetCatalogue.Find(sid);
                if (species is null || species.PriceId != priceId || seq < 1 || seq > _petSlots) return PetError;
                if (_pets.Any(pet => pet.Seq == seq)) return "error=\"msgbox_pet_slot_full\"";
                if (_pets.Any(pet => pet.Sid == sid)) return "error=\"msgbox_pet_already_owned\"";
                if (!TrySpendCurrency(1, PetSpecies.GoldPrice)) return PetMoneyError;

                var id = (NextPid++).ToString(CultureInfo.InvariantCulture);
                _pets.Add(new(id, sid, seq, species.Name));
                return $"id={PetQuote(id)}";
            }
        }

        internal string ExpandPetWarehouse(int currency)
        {
            lock (_stateLock)
            {
                if (_petSlots >= PetMaxSlots || currency != 1) return $"{PetError}\nexpandedSlot={_petSlots}";
                if (!TrySpendCurrency(1, PetSlotPrice))
                    return $"error=\"msgbox_common_conditionkey_128\"\nexpandedSlot={_petSlots}";
                _petSlots = Math.Min(_petSlots + PetPageSize, PetMaxSlots);
                return $"expandedSlot={_petSlots}\ngp={Gp}";
            }
        }

        internal string ReleasePet(string? id)
        {
            lock (_stateLock)
                return _pets.RemoveAll(pet => pet.Id == id) == 1 ? "error=nil" : PetError;
        }

        internal string RenamePet(string? id, string? name, int currency)
        {
            name = name?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 24 || name.Any(char.IsControl) || currency != 1)
                return PetError;
            return UpdatePet(id, pet => TrySpendCurrency(currency, PetRenamePrice) ? pet with { Name = name } : null, PetMoneyError);
        }

        internal string PlacatePet(string? id, int currency)
        {
            if (currency != 1) return PetError;
            return UpdatePet(id, pet => pet.NeedPlacate && TrySpendCurrency(currency, PetPlacatePrice)
                ? pet with { NeedPlacate = false } : null);
        }

        internal string FeedPet(string? id) => UpdatePet(id, pet =>
        {
            if (pet.Grade >= PetMaxGrade) return null;
            if (pet.StarterFood <= 0 && !TryConsumeStorageResource(3, PetFood, 1)) return null;
            var exp = pet.Exp + 20;
            return pet with
            {
                StarterFood = Math.Max(0, pet.StarterFood - 1),
                Grade = exp >= PetUpgradeExp ? pet.Grade + 1 : pet.Grade,
                Exp = exp % PetUpgradeExp
            };
        });

        internal string SetPetEquipped(string? id, bool equipped)
        {
            lock (_stateLock)
            {
                if (!_pets.Any(pet => pet.Id == id)) return PetError;
                for (var index = 0; index < _pets.Count; index++)
                {
                    var pet = _pets[index];
                    if (pet.Id == id) _pets[index] = pet with { Equipped = equipped };
                    else if (equipped && pet.Equipped) _pets[index] = pet with { Equipped = false };
                }
                return "error=nil";
            }
        }

        internal string UpgradePetSkill(string? id, int currency)
        {
            if (currency != 1) return PetError;
            return UpdatePet(id, pet => pet.SkillLevel < PetMaxSkillLevel && TrySpendCurrency(currency, PetSkillPrice)
                ? pet with { SkillLevel = pet.SkillLevel + 1 } : null);
        }

        internal string BuildPetSkill(string? id, bool tooltip)
        {
            lock (_stateLock)
            {
                if (_pets.Find(pet => pet.Id == id) is not { } pet) return PetError;
                var skill = PetSkillEntry(pet.SkillLevel);
                if (!tooltip) return "skill=" + skill;
                var skills = pet.SkillLevel == PetMaxSkillLevel ? "{" + skill + "}" :
                    PetTable([skill, PetSkillEntry(pet.SkillLevel + 1)]);
                return $"id={PetQuote(pet.Id)} type=9 skills={skills}";
            }
        }

        internal string BuildPetTip(int sid, string? id)
        {
            lock (_stateLock)
            {
                var owned = id is null ? null : _pets.Find(pet => pet.Id == id);
                var species = PetCatalogue.Find(id is null ? sid : owned?.Sid ?? 0);
                if (species is null) return PetError;
                var grade = owned?.Grade ?? PetSpecies.InitialGrade;
                var level = owned?.SkillLevel ?? 1;
                var force = PetForce(grade, level);
                return $"id={PetQuote(owned?.Id ?? sid.ToString(CultureInfo.InvariantCulture))} type=8 " +
                    $"subType={species.Subtype} resource={PetQuote(species.Resource)} icon={PetQuote(species.Icon(grade))} " +
                    $"displayName={PetQuote(species.DisplayName)} description={PetQuote(species.Description)} " +
                    $"name={PetQuote(owned?.Name ?? species.Name)} grade={grade} unit={species.Mood} unitType=2 isNoble=\"Y\" " +
                    $"level={level} battleForce={force} ventureForce={force} isEquipped={PetFlag(owned?.Equipped == true)} " +
                    $"isSys={(owned is null ? "true" : "false")} isBind=\"N\" bindType=2 isRenew=false canUnbind=false";
            }
        }

        internal string BuildPetShortcuts(string? id)
        {
            lock (_stateLock)
            {
                if (_pets.Find(pet => pet.Id == id) is not { } pet) return PetError;
                var conditions = Enumerable.Range(1, 10).Select(index =>
                    $"{{id=\"{index * 10}\",displayName={PetQuote(index == 10 ? "战斗开始或角色复活后" : $"生命值低于{index * 10}%")}}}");
                var slots = (pet.Shortcuts ?? DefaultPetShortcuts).Select(shortcut =>
                    $"{{slot={shortcut.Slot},sysPetCustomSkillId=\"{shortcut.Condition}\",playerPackSlot={shortcut.PackSlot}," +
                    $"isActive={(shortcut.Active ? 1 : 0)}}}");
                return $"sysPetCustomSkills={PetTable(conditions)}\nplayerPetCustomSkills={PetTable(slots)}";
            }
        }

        internal string UpdatePetShortcut(string? id, int slot, int condition, int packSlot, bool active)
        {
            if (slot is < 1 or > 5 || condition is < 10 or > 100 || condition % 10 != 0 || packSlot is < -1 or > 12)
                return PetError;
            return UpdatePet(id, pet =>
            {
                var shortcuts = (PetShortcut[])(pet.Shortcuts ?? DefaultPetShortcuts).Clone();
                shortcuts[slot - 1] = new(slot, condition, packSlot, active && packSlot > 0);
                return pet with { Shortcuts = shortcuts };
            });
        }

        private string UpdatePet(string? id, Func<PetSnapshot, PetSnapshot?> change, string failure = PetError)
        {
            lock (_stateLock)
            {
                var index = _pets.FindIndex(pet => pet.Id == id);
                if (index < 0) return PetError;
                if (change(_pets[index]) is not { } result) return failure;
                _pets[index] = result;
                return "error=nil";
            }
        }

        private string PetEntry(PetSnapshot pet)
        {
            var species = PetCatalogue.Find(pet.Sid)!;
            var food = AddInventoryCounts(GetStorageResourceCount(3, PetFood), pet.StarterFood);
            return "{" + PetSpeciesFields(species, pet.Grade, pet.SkillLevel) +
                $",id={PetQuote(pet.Id)},sid=\"{pet.Sid}\",seq={pet.Seq},name={PetQuote(pet.Name)}," +
                $"exp={pet.Exp},skillLevel={pet.SkillLevel},isEquipped={PetFlag(pet.Equipped)},needPlacate={PetFlag(pet.NeedPlacate)}," +
                $"placatePrice={PetPrice(PetPlacatePrice)},food={{sid=\"20592\",type=3,subType=100,grade=1," +
                $"resource=\"{PetFood}\",displayName=\"id_datalist_pet_food01\",quantity={food}}}}}";
        }

        private static string PetSpeciesFields(PetSpecies pet, int grade, int level) =>
            $"resource={PetQuote(pet.Resource)},icon={PetQuote(pet.Icon(grade))},displayName={PetQuote(pet.DisplayName)}," +
            $"description={PetQuote(pet.Description)},subtype={pet.Subtype},unitType=2,unit={pet.Mood}," +
            $"isNoble=\"Y\",grade={grade},upgradeExp={PetUpgradeExp},battleForce={PetForce(grade, level)},ventureForce={PetForce(grade, level)}";

        private static int PetForce(int grade, int level) => grade * 20 + PetHealAmounts[level - 1] * 4;

        private static string PetSkillEntry(int level)
        {
            var maximum = level == PetMaxSkillLevel;
            return $"{{resource=\"pet_skill01\",displayName=\"tips_pet_attr_encourage_01\",level={level}," +
                $"isMaximum={PetFlag(maximum)},nextLevel={{isMaximum={PetFlag(maximum)},price={(maximum ? "{}" : PetPrice(PetSkillPrice))}}}," +
                $"params={{threshold=50,interval=5,duration=20,cooldown=25,amount={PetHealAmounts[level - 1]}}}}}";
        }

        private static (int Page, int Pages) PetPage(int request, int slots)
        {
            var pages = (slots + PetPageSize - 1) / PetPageSize;
            return (Math.Clamp(request, 1, pages), pages);
        }

        private static string PetTable(IEnumerable<string> entries) => "{" + string.Join(',', entries) + "}";
        private static string PetPrice(int gold) => $"{{{{currency=1,price={gold}}}}}";
        private static string PetFlag(bool value) => value ? "\"Y\"" : "\"N\"";
        private static string PetQuote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";

        private void RestorePets(PlayerStateSnapshot snapshot)
        {
            _petSlots = Math.Clamp(snapshot.PetUnlockedSlots / PetPageSize * PetPageSize, PetPageSize, PetMaxSlots);
            foreach (var pet in snapshot.Pets ?? [])
            {
                if (string.IsNullOrWhiteSpace(pet.Id) || PetCatalogue.Find(pet.Sid) is null || pet.Seq < 1 || pet.Seq > _petSlots ||
                    _pets.Any(existing => existing.Id == pet.Id || existing.Sid == pet.Sid || existing.Seq == pet.Seq)) continue;
                _pets.Add(pet with
                {
                    Grade = Math.Clamp(pet.Grade, 1, PetMaxGrade),
                    SkillLevel = Math.Clamp(pet.SkillLevel, 1, PetMaxSkillLevel),
                    Equipped = pet.Equipped && !_pets.Any(existing => existing.Equipped),
                    Shortcuts = pet.Shortcuts is { Length: 5 } ? pet.Shortcuts : null
                });
            }
        }
    }
}
