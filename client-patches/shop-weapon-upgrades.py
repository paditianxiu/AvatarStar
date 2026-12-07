import sys
from pathlib import Path

# Apply to the extracted current client scripts, keeping its existing shop tabs and controls.
kind, source, destination = sys.argv[1:]
lua = Path(source).read_text(encoding='utf-8-sig')


def replace_once(before, after):
    global lua
    if lua.count(before) != 1:
        raise ValueError(f'Unexpected {kind} script layout near {before[:80]!r}')
    lua = lua.replace(before, after, 1)


if kind == 'shop':
    replace_once('local tc_right = Gui.TabControl {', '''local shop_search = Gui.Textbox {
  Location = Vector2(22, 682),
  Size = Vector2(172, 30),
  MaxLength = 48,
  FontSize = 16,
  Hint = _T("UI_lobby_Name"),
}(ctrl_shop, nil)
local btn_shop_search = Gui.Button {
  Location = Vector2(201, 678),
  Size = Vector2(74, 37),
  Text = _T("UI_common_Search"),
}(ctrl_shop, nil)
local btn_shop_reset = Gui.Button {
  Location = Vector2(280, 678),
  Size = Vector2(74, 37),
  Text = _T("UI_common_Initialize"),
}(ctrl_shop, nil)
local shop_keyword = ""
local shop_request_id = 0
local setting_shop_page = false

local function ApplyShopSearch()
  shop_keyword = (shop_search.Text or ""):match("^%s*(.-)%s*$")
  for _, pages in ipairs(st_page) do
    for _, page in ipairs(pages) do
      page[1], page[2] = 1, 1
    end
  end
  RequestBuyList()
end

shop_search.EventValueEnter = ApplyShopSearch
btn_shop_search.EventClick = ApplyShopSearch
function btn_shop_reset.EventClick()
  shop_search.Text = ""
  ApplyShopSearch()
end

local tc_right = Gui.TabControl {''')
    replace_once('''RequestBuyList = function()
  pg_buy.PageCount = st_page[tc_buy_t.SelectedIndex + 1][tc_buy_st.SelectedIndex + 1][2]
  pg_buy.CurrIndex = st_page[tc_buy_t.SelectedIndex + 1][tc_buy_st.SelectedIndex + 1][1]''', '''RequestBuyList = function()
  setting_shop_page = true
  pg_buy.PageCount = st_page[tc_buy_t.SelectedIndex + 1][tc_buy_st.SelectedIndex + 1][2]
  pg_buy.CurrIndex = st_page[tc_buy_t.SelectedIndex + 1][tc_buy_st.SelectedIndex + 1][1]
  setting_shop_page = false''')
    replace_once('function pg_buy.EventIndexChanged(sender, e)\n', '''function pg_buy.EventIndexChanged(sender, e)
  if setting_shop_page then return end
''')
    replace_once('  args.occupation = GetO()\n', '''  args.occupation = GetO()
  args.q = shop_keyword
  shop_request_id = shop_request_id + 1
  local request_id = shop_request_id
''')
    replace_once('  if GetBuyStType() then\n    interface = "get_freshman_item_list"',
                 '  if GetBuyStType() and shop_keyword == "" then\n    interface = "get_freshman_item_list"')
    replace_once('''    pg_buy.PageCount = data.pages
    LimitMsgError = {}
    if not GetBuyT() then
      if data.page ~= GetBuyP() then
        return
      end
    elseif data.t ~= GetBuyT() or data.st ~= GetBuySt() or data.page ~= GetBuyP() or data.occupation ~= GetO() then
      return
    end
    st_page[tc_buy_t.SelectedIndex + 1][tc_buy_st.SelectedIndex + 1][2] = pg_buy.PageCount''', '''    if request_id ~= shop_request_id or (data.q or "") ~= shop_keyword then
      return
    end
    if GetBuyT() and (data.t ~= GetBuyT() or data.st ~= GetBuySt() or data.occupation ~= GetO()) then
      return
    end
    setting_shop_page = true
    pg_buy.PageCount = data.pages
    pg_buy.CurrIndex = data.page
    setting_shop_page = false
    LimitMsgError = {}
    local selection = st_page[tc_buy_t.SelectedIndex + 1][tc_buy_st.SelectedIndex + 1]
    selection[1], selection[2] = data.page, data.pages''')
elif kind == 'tip':
    replace_once('''    tip_t[t].tip(data)
  end
  it:Show()''', '''    tip_t[t].tip(data)
  end
  if data.upgradeEffect then
    it:SetPerformance(1, data.upgradeLabel, data.upgradeEffect, white)
  end
  it:Show()''')
else:
    raise ValueError(f'Unknown script {kind}')

Path(destination).write_text(lua, encoding='utf-8')
