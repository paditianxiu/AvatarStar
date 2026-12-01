function PersonalInfo.rpc_weapon_decomposition()
  local info = PersonalInfo
  local item = info.menDt
  if not item or not item.pid then
    return
  end
  ComFuc.isOnDecomposition = true
  rpc.safecall("weapon_decomposition", {
    itemId = item.pid,
    itemType = info.depotCurr + 1,
  }, function(data)
    ComFuc.isOnDecomposition = false
    info.rpc_storage_storage_list(info.ui.pb_depot.CurrIndex)
    if not GainGoods then
      require("/scripts/lobby/gainGoods.lua")
    end
    gui:PlayAudio("convert_item")
    GainGoods.Show(data.list, nil, "tip_sys_decomposition_prize")
  end, function()
    ComFuc.isOnDecomposition = false
  end)
end
