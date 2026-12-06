local function original() end
original()

local function install()
    local state = ptr_cast(game.CurrentState, "Client.StateMainGame")
    if not state then return end

    local scopes = { "all", "team", "whisper" }
    local names = { "所有人", "队伍", "密语" }
    local history = {}
    local selected, lastWhisper = 1, nil
    local modal, ui
    local busy = false
    local blue = ARGB(255, 99, 176, 227)
    local white = ARGB(255, 224, 234, 245)
    local muted = ARGB(255, 147, 163, 183)
    local dark = ARGB(242, 14, 22, 38)
    local transparent = ARGB(0, 0, 0, 0)
    local passthrough = PushCmd.OnServerCmd

    local function addLine(line)
        if selected == 1 or line.scope == scopes[selected] or line.scope == "notice" then
            ui.history:AddMessage(line.kind, line.sender, line.text)
        end
    end

    local function remember(scope, kind, sender, text)
        local line = { scope = scope, kind = kind, sender = sender, text = text }
        history[#history + 1] = line
        if #history > 120 then table.remove(history, 1) end
        if ui then addLine(line) end
    end

    local function selectChannel(index)
        selected = index
        local input = ui.inputs[1]
        for i, tab in ipairs(ui.tabs) do tab.TextColor = i == index and white or muted end
        ui.underline.Location = Vector2(8 + (index - 1) * 59, 29)
        ui.channel.Text = names[index]
        ui.status.Text = index == 3 and (lastWhisper and ("密语对象 " .. lastWhisper) or "输入 玩家名:消息") or ""
        ui.history:ClearMessage()
        for _, line in ipairs(history) do addLine(line) end
        input.Focused = true
    end

    local function close()
        if not modal then return end
        local closing = modal
        modal, ui = nil, nil
        closing.screen.EventEscPressed = nil
        closing.Close()
        if ptr_cast(game.CurrentState, "Client.StateMainGame") == state then
            state.EscHasFocus = false
            gui.Focused = true
        end
    end

    local function send(input)
        if busy or not ui or not input.Focused then return end
        local text = input.Text:match("^%s*(.-)%s*$")
        if text == "" then close(); return end
        local target = ""
        if selected == 3 then
            local explicit, body = text:match("^(.-):%s*(.+)$")
            if not explicit then explicit, body = text:match("^(.-)：%s*(.+)$") end
            if explicit then target, text = explicit:match("^%s*(.-)%s*$"), body
            else target = lastWhisper or "" end
            if target == "" then ui.status.Text = "请输入 玩家名:消息"; return end
        end
        local current, draft = modal, input.Text
        busy = true
        -- Use the game's Textbox confirmation event so the native IME handles composition.
        local accepted = game:RpcCall("battle_chat", { scope = scopes[selected], target = target, message = text },
            function(result)
                if modal ~= current then return end
                busy = false
                local response = result and rpc.load_result(result)
                if response and response.ok == 1 and not response.message then
                    if input.Text == draft then input.Text = "" end
                else
                    ui.status.Text = response and response.message or "发送失败"
                end
            end)
        if not accepted then busy = false; ui.status.Text = "连接不可用" end
    end

    local function open()
        if modal or state.EscHasFocus then return end
        modal = ModalWindow.GetNew("transparent")
        modal.screen.AllowEscToExit = false
        modal.screen.BackgroundColor = transparent
        modal.screen.EventEscPressed = close
        modal.root.Dock = "kDockFill"
        local width = math.min(460, gui.Size.x - 24)
        local hudClearance = 156
        local height = math.min(274, gui.Size.y - hudClearance - 12)
        local inputY = height - 30
        local inputLocation, inputSize = Vector2(85, inputY + 2), Vector2(width - 95, 26)
        ui = Gui.Create(modal.root) {
            Gui.Control "panel" {
                Location = Vector2(12, math.max(8, gui.Size.y - height - hudClearance)),
                Size = Vector2(width, height), BackgroundColor = dark,
                Gui.Control { Size = Vector2(width, 2), BackgroundColor = blue, CanFocus = false },
                Gui.Control "underline" { Size = Vector2(54, 2), BackgroundColor = blue, CanFocus = false },
                Gui.Label {
                    Location = Vector2(182, 3), Size = Vector2(width - 190, 26),
                    Text = "Tab 切换频道   Enter 发送   Esc 关闭", FontSize = 12,
                    TextAlign = "kAlignRightMiddle", TextColor = muted, CanFocus = false,
                },
                Gui.NewMessagePanel "history" {
                    Location = Vector2(5, 34), Size = Vector2(width - 10, height - 83),
                    Style = "LobbyBattleGame.MessagePanel", BackgroundColor = transparent,
                    Padding = Vector4(6, 3, 5, 3), FontSize = 14, LineGap = 2,
                    MaxTextWidth = width - 34, OnePageLineNum = math.floor((height - 90) / 17),
                    MaxLineNum = 120, ScrollBarWidth = 10, ScrollBarButtonSize = 10, CanFocus = false,
                },
                Gui.Label "status" {
                    Location = Vector2(10, height - 51), Size = Vector2(width - 20, 20),
                    FontSize = 12, TextColor = muted, CanFocus = false,
                },
                Gui.Control {
                    Location = Vector2(0, inputY), Size = Vector2(width, 30),
                    BackgroundColor = ARGB(245, 7, 12, 24), CanFocus = false,
                },
                Gui.Label "channel" {
                    Location = Vector2(7, inputY + 4), Size = Vector2(70, 23),
                    BackgroundColor = ARGB(255, 41, 64, 92), TextAlign = "kAlignCenterMiddle",
                    FontSize = 14, TextColor = white, CanFocus = false,
                },
            },
        }
        ui.tabs, ui.inputs = {}, {}
        for i, name in ipairs(names) do
            ui.tabs[i] = Gui.Button {
                Location = Vector2(6 + (i - 1) * 59, 3), Size = Vector2(58, 26),
                Style = "Gui.Button", Text = name, FontSize = 14, CanFocus = false,
                EventClick = function() selectChannel(i) end,
            }(ui.panel)
        end
        -- The stock Control moves focus on Tab. Two Textboxes let us observe this
        -- and return focus to the visible editor without intercepting Windows input.
        for i = 1, 2 do
            ui.inputs[i] = Gui.Textbox {
                Location = i == 1 and inputLocation or Vector2(0, 0),
                Size = i == 1 and inputSize or Vector2(1, 1),
                TabFocus = true, TextColor = white, BackgroundColor = transparent,
                MaxLength = 80, FontSize = 14, Enable = not game.isNoSpeak,
                EventValueEnter = send,
            }(ui.panel)
        end
        busy = false
        state.EscHasFocus = true
        selectChannel(selected)
        local current = modal
        local function watchTab()
            if modal ~= current or ptr_cast(game.CurrentState, "Client.StateMainGame") ~= state then return end
            if ui.inputs[2].Focused then
                ui.inputs[1].Text = ui.inputs[1].Text .. ui.inputs[2].Text
                ui.inputs[2].Text = ""
                selectChannel(selected % #scopes + 1)
            end
            Task.Schedule(watchTab, 0.035)
        end
        Task.Schedule(watchTab, 0.035)
    end

    function state.EventServerCmd(sender, args)
        local data = rpc.load_result(args.Details)
        if data and data.cmd == "battle_chat" and type(data.sender) == "string" and type(data.message) == "string" then
            local label = data.sender
            if data.scope == "whisper" then
                lastWhisper = data.outgoing and data.target or data.sender
                label = data.outgoing and ("对 " .. data.target) or (data.sender .. " 对你")
            end
            remember(data.scope, "kNone", label, data.message)
        elseif data and data.cmd == "battle_chat_open" then
            open()
        elseif data and data.cmd == "loudspeaker" and type(data.sender) == "string" and type(data.message) == "string" then
            local label = data.systemAnnouncement and data.sender or ("【喇叭】" .. data.sender)
            remember("notice", "kSys", label, data.message)
            if not ui then game:SystemMessage(label .. "  " .. data.message, "/info") end
            local showInLobby = PushCmd.cmdTable.loudspeaker
            if showInLobby then showInLobby(data) end
        else
            passthrough(sender, args)
        end
    end

    local library = ".\\AvatarStar.BattleChatInput.dll"
    if not (package and package.loadlib) then return end
    local poll, err = package.loadlib(library, "as_chat_poll")
    if not poll then
        print("battle-chat input: " .. tostring(err))
        return
    end
    local suspend = assert(package.loadlib(library, "as_chat_suspend"))
    local detach = assert(package.loadlib(library, "as_chat_detach"))

    local function watchChatKey()
        if ptr_cast(game.CurrentState, "Client.StateMainGame") ~= state then
            detach()
            return
        end
        -- This client exposes EscHasFocus; reading SelectHasFocus raises a Lua error.
        if modal or state.EscHasFocus then
            suspend()
        elseif poll(true) then
            suspend()
            open()
        end
        Task.Schedule(watchChatKey, 0.02)
    end
    watchChatKey()
end

local ok, err = pcall(install)
if not ok then print("battle-chat: " .. tostring(err)) end
