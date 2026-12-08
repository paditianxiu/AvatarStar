-- Runs in the native PlayerCardInherit module. Reuse the existing buttons and store panel.
local quote = rpc_refit_need_inherit
local targetOnly
function rpc_refit_need_inherit(targetSelected)
  targetOnly = targetSelected
  return quote(targetSelected)
end

function UpdateMaterialQuickBuy(row, sid, own, need)
  local button = PersonalInfo.ui["mastery_refit_buy_" .. row]
  if not button then return end
  sid = tonumber(sid)
  button.Visible = sid ~= nil and sid > 0 and own < need
  if not button.Visible then return end
  button.EventClick = function()
    if not QuickBuy then require("shop/quick_buy.lua") end
    QuickBuy.Show {t = 3, sid = sid}
    QuickBuy.callback = function()
      -- The selections may have been cleared while the shop was open.
      pcall(rpc_refit_need_inherit, targetOnly)
    end
  end
end
