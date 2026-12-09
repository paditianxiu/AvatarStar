namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        internal const int InitialDepotPages = 17;
        internal const int MaxDepotPages = 50;
        private int _depotPageCount = InitialDepotPages;

        internal int DepotPageCount
        {
            get { lock (_stateLock) return _depotPageCount; }
        }

        internal static int DepotExpansionPrice(int currency) => currency switch
        {
            1 => 1000,
            2 or 4 => 10,
            _ => 0
        };

        internal string ExpandDepot(int currency, out bool expanded)
        {
            lock (_stateLock)
            {
                expanded = false;
                if (_depotPageCount >= MaxDepotPages) return Error("msgbox_common_conditionkey_131");

                var price = DepotExpansionPrice(currency);
                if (price == 0) return Error("msgbox_common_conditionkey_010");
                if (!TrySpendCurrency(currency, price))
                {
                    return Error(currency switch
                    {
                        2 => "msgbox_common_conditionkey_129",
                        4 => "msgbox_common_conditionkey_195",
                        _ => "msgbox_common_conditionkey_128"
                    });
                }

                _depotPageCount++;
                expanded = true;
                return $"ok = 1\npageCount={_depotPageCount}\ncurrency={currency}\nprice={price}\ngp={Gp}\nmb={Mb}\ntb={Tb}";

                string Error(string key) => $"error=\"{key}\"\npageCount={_depotPageCount}";
            }
        }
    }
}
