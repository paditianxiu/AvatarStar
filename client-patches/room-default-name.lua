local roomDialog = CreateRoom
local showModal = roomDialog.ShowModal

roomDialog.ShowModal = function(...)
  local ui = roomDialog.ui
  -- The lobby enables player count for creation and disables it for room settings.
  if ui.cb_client_count.Enable then
    local name = SelectCharacter and SelectCharacter.role_text
    if type(name) == "string" and name:find("%S") then
      local template = GetUTF8Text("UI_battlefield_strings_Room")
      if ui.tb_room_name.Text == string.format(template, "") then
        ui.tb_room_name.Text = string.format(template, name)
      end
    end
  end
  return showModal(...)
end
