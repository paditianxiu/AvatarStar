function PushCmd.cmdTable.loudspeaker(data)
  if type(data.sender) ~= "string" or type(data.message) ~= "string" then
    return
  end
  local isSystem = data.systemAnnouncement == true
  local sender = isSystem and data.sender or ("【喇叭】" .. data.sender)
  local public = Lobby and Lobby.ui and Lobby.ui.sys_pulic
  if public then
    public:AddMessage(isSystem and "/sys" or "kNone", sender, data.message)
  end
  local room = LobbyPlayGame and LobbyPlayGame.ui and LobbyPlayGame.ui.msg_panel
  if room and room ~= public then
    room:AddMessage(isSystem and "kSys" or "kNone", sender, data.message)
  end
end
