local queued = false
local requestPending = false
local generation = 0

local function reset(state)
    generation = generation + 1
    queued = false
    requestPending = false
    state:SetMatching(false)
    OnCloseWaitting(false)
end

function LocalBattlefieldStart(state, mode, matchType)
    if matchType ~= 0 then
        return state:MatchingGame(mode, matchType)
    end
    if queued then return false end
    generation = generation + 1
    local requestGeneration = generation
    queued = true
    requestPending = true
    state:SetMatching(true)
    rpc.safecall("battlefield_queue_join", { mode = mode }, function(data)
        if requestGeneration ~= generation then return end
        requestPending = false
        if data.ok ~= 1 then reset(state) end
    end, function()
        if requestGeneration == generation then reset(state) end
    end)
    return true
end

function LocalBattlefieldProgress(state)
    if not queued then
        state:RequestMatchingProgress()
        return
    end
    if requestPending then return end
    requestPending = true
    local requestGeneration = generation
    rpc.safecall("battlefield_queue_poll", {}, function(data)
        if requestGeneration ~= generation then return end
        requestPending = false
        if data.queued ~= 1 then
            reset(state)
        elseif data.roomUid and data.roomUid > 0 then
            reset(state)
            state:EnterRoom(data.roomUid, "")
        else
            Lobby.ShowMatchGameCount(data.players or 1, 2)
        end
    end, function()
        if requestGeneration == generation then reset(state) end
    end)
end

function LocalBattlefieldCancel(state)
    if not queued then
        state:CancelMatchingGame()
        return
    end
    reset(state)
    rpc.safecall("battlefield_queue_cancel", {}, function() end)
end
