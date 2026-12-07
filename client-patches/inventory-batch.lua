-- Extend the native MultiSelect panel with the tabs supported by the inventory RPCs.
local panel = MultiSelect
local settings = panel.MODES
local decompose = settings.decompose
local propsTab = 2
local cardTab = panel.CARD_TAB
local weaponTab = panel.WEAPON_TAB
local waiting = false

decompose.tabs[propsTab] = true
decompose.tabs[cardTab] = true
decompose.banner = "批量分解已开启 - 点击物品选择或取消（%d/%d）"
decompose.equipped = settings.trash.equipped
decompose.confirm = "确定分解选中的全部 %d 件物品吗？"
decompose.done = "已分解 %d 件"
decompose.minGrade = nil

local originalCellDown = panel.OnCellDown
function panel.OnCellDown(cell, sender)
  if panel.Owns(sender) then
    if waiting then return true end
    local info = PersonalInfo
    local row = info.dptDt and info.dptDt[cell]
    if panel.mode == "decompose" and row and row.pid and not panel.picked[row.pid] then
      local subtype = tonumber(row.subType or row.subtype)
      local grade = tonumber(row.grade) or 1
      local sid = tonumber(row.sid)
      if info.depotCurr == weaponTab and grade < 2 then
        panel.Say(decompose.lowGrade)
        return true
      elseif info.depotCurr == propsTab and not ((grade >= 2 and (subtype == 302 or subtype == 303)) or sid == 442 or sid == 443) then
        panel.Say("请选择可分解的宝石、珠宝或礼包")
        return true
      end
    end
  end
  return originalCellDown(cell, sender)
end

local originalConfirm = panel.Confirm
function panel.Confirm()
  if waiting then return end
  if PersonalInfo.depotCurr == cardTab then
    settings.trash.confirm = "确定丢弃选中的全部 %d 张造型卡吗？卡上的镶嵌物也会丢弃"
    decompose.confirm = "确定分解选中的全部 %d 张造型卡吗？卡上的宝石和珠宝会返还至仓库"
  else
    settings.trash.confirm = "确定丢弃选中的全部 %d 件物品吗？丢弃后无法恢复"
    decompose.confirm = "确定分解选中的全部 %d 件物品吗？"
  end
  originalConfirm()
end

function panel.Send()
  if waiting or not panel.active or panel.count == 0 then return end
  local mode = panel.mode
  local info = PersonalInfo
  local tab = info.depotCurr
  local ids = table.concat(panel.order, ";") .. ";"
  local isDecomposition = mode == "decompose"
  waiting = true
  if isDecomposition then ComFuc.isOnDecomposition = true end

  local function refresh()
    waiting = false
    if isDecomposition then ComFuc.isOnDecomposition = false end
    if info.mainCurr ~= 2 or info.depotCurr ~= tab then return false end
    panel.TabChanged()
    info.rpc_storage_storage_list(info.ui.pb_depot.CurrIndex)
    return true
  end

  local function reply(data)
    local showStatus = refresh()
    local done = tonumber(data.done) or 0
    local skipped = tonumber(data.skipped) or 0
    local action = settings[mode]
    if isDecomposition and data.list and #data.list > 0 then
      require("/scripts/lobby/gainGoods.lua")
      gui:PlayAudio("convert_item")
      GainGoods.Show(data.list, nil, "tip_sys_decomposition_prize")
    elseif not isDecomposition then
      gui:PlayAudio("recyclebin")
    end
    if showStatus and skipped > 0 then
      local reason = data.skipKey and GetUTF8Text(data.skipKey) or ""
      panel.Say(string.format(action.skipped, done, skipped, reason), panel.RESULT_TICKS)
    elseif showStatus then
      panel.Say(string.format(action.done, done), panel.RESULT_TICKS)
    end
  end

  if isDecomposition then
    rpc.safecall("weapon_decomposition", { itemIds = ids, itemType = tab + 1 }, reply, refresh)
  else
    rpc.safecall("storage_remove", { pids = ids, t = tab + 1 }, reply, refresh)
  end
end
