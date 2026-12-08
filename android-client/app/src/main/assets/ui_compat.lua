-- Android bindings for the original PDE bytecode, GUI controls and scene lifecycle.
local _, _, version = ...
local openScript, request, callerDirectory = load_pde_script, android_request, pde_caller_directory
load_pde_script, android_request, pde_caller_directory = nil, nil, nil
-- These two archives are mounted by Android before the Windows bootstrap runs.
local mounted = { ["./AvatarStar_actors.pde"] = true, ["./AvatarStar_costumes.pde"] = true }
local path = { kVirtualRead = 0 }
function path.MountVFS(first, second) return mounted[second] or mounted[first] or false end
function path.Exists(first, second)
    local marker = type(second) == "string" and second or first
    return marker == "/finalcombat/actors.mounted" or marker == "/costumes/pack.mounted"
end
Core = { Path = path }
Path = path
function print() end
table.unpack = table.unpack or unpack
local styles, skins, texts = {}, {}, {}
local vectorMeta = {}
local function vector(x, y, z, w)
    if type(x) == "table" then return setmetatable({ x = x.x, y = x.y, z = x.z, w = x.w }, vectorMeta) end
    return setmetatable({ x = x or 0, y = y or 0, z = z or 0, w = w or 0 }, vectorMeta)
end
local function vectorMath(operation)
    return function(a, b)
        if type(a) == "number" then a = vector(a, a, a, a) end
        if type(b) == "number" then b = vector(b, b, b, b) end
        return vector(operation(a.x, b.x), operation(a.y, b.y), operation(a.z, b.z), operation(a.w, b.w))
    end
end
vectorMeta.__add = vectorMath(function(a, b) return a + b end)
vectorMeta.__sub = vectorMath(function(a, b) return a - b end)
vectorMeta.__mul = vectorMath(function(a, b) return a * b end)
vectorMeta.__div = vectorMath(function(a, b) return a / b end)
vectorMeta.__unm = function(a) return vector(-a.x, -a.y, -a.z, -a.w) end
Vector2, Vector3, Vector4 = vector, vector, vector
local colorMeta = {}
function colorMeta.__eq(a, b)
    return a.a == b.a and a.r == b.r and a.g == b.g and a.b == b.b
end
function ARGB(a, r, g, b)
    return setmetatable({a = a or 0, r = r or 0, g = g or 0, b = b or 0}, colorMeta)
end
function XRGB(r, g, b) return ARGB(255, r, g, b) end
local function colorByte(value)
    return math.floor(math.max(0, math.min(255, value)))
end
local function packedColor(color)
    if getmetatable(color) ~= colorMeta then return color end
    -- PDE animations interpolate channels as floats. The renderer receives a packed ARGB value.
    return colorByte(color.a) * 16777216 + colorByte(color.r) * 65536 + colorByte(color.g) * 256 + colorByte(color.b)
end

local scriptPaths = { iconsD = "sys/iconsD.lua", iconsF = "sys/iconsF.lua",
    skinF = "sys/skinF.lua", comFuc = "sys/comFuc.lua" }
local loadedScripts, scriptDirectories = {}, {}
local function cleanPath(path)
    local parts = {}
    for part in path:gmatch("[^/]+") do
        if part == ".." then
            if #parts == 0 then return nil end
            parts[#parts] = nil
        elseif part ~= "." then
            parts[#parts + 1] = part
        end
    end
    return table.concat(parts, "/")
end
function require(name)
    local key = name:gsub("^/scripts/", "/"):gsub("^/+", ""):gsub("\\", "/"):gsub("%.lua$", "")
    local path = scriptPaths[key] or (key .. ".lua")
    local directory = callerDirectory() or scriptDirectories[#scriptDirectories]
    local chunk
    if directory and not scriptPaths[key] and name:sub(1, 1) ~= "/" then
        local relative = cleanPath(directory .. path)
        if relative then
            if loadedScripts[relative:lower()] ~= nil then return loadedScripts[relative:lower()] end
            chunk = openScript(relative)
            if chunk then path = relative end
        end
    end
    if loadedScripts[path:lower()] ~= nil then return loadedScripts[path:lower()] end
    chunk = chunk or assert(openScript(path), "Missing PDE script: " .. path)
    local canonical = path:lower()
    loadedScripts[canonical] = true
    scriptDirectories[#scriptDirectories + 1] = path:match("^(.*/)") or ""
    local ok, result = pcall(chunk, key)
    scriptDirectories[#scriptDirectories] = nil
    if not ok then loadedScripts[canonical] = nil; error(result, 0) end
    if result ~= nil then loadedScripts[canonical] = result
    elseif package.loaded[key] ~= nil then loadedScripts[canonical] = package.loaded[key] end
    return loadedScripts[canonical]
end

local constructors, methods = {}, {}
local widgets = setmetatable({}, { __mode = "v" })
local nextId = 0
local widgetMeta = {}
function widgetMeta.__index(widget, key)
    if key == "SelectedItemNoScroll" and widget.kind == "ListTreeView" then key = "SelectedItem" end
    if key == "Parent" then return widget.parent end
    if key == "FirstChild" then return widget.children[1] end
    if key == "LastChild" then return widget.children[#widget.children] end
    if key == "Next" then
        if not widget.parent then return nil end
        local siblings = widget.parent.children
        for i, child in ipairs(siblings) do if child == widget then return siblings[i + 1] end end
        return nil
    end
    local value = widget.properties[key]
    if value ~= nil then return value end
    local style = styles[widget.properties.Style or ("Gui." .. widget.kind)]
    if style and style[key] ~= nil then return style[key] end
    if widget.kind == "Slider" and key == "CurValue" then return widget.MinValue or 0 end
    return methods[key]
end
function widgetMeta.__newindex(widget, key, value)
    if key == "SelectedItemNoScroll" and widget.kind == "ListTreeView" then key = "SelectedItem" end
    if key == "Parent" then
        if value == false then value = nil end
        -- Native SetParent appends even when the parent is unchanged. PDE tabs use it to stack above the page.
        if value == widget.parent and (not value or value.children[#value.children] == widget) then return end
        local ancestor = value
        while ancestor do
            assert(ancestor ~= widget, "GUI parenting cycle")
            ancestor = ancestor.parent
        end
        if widget.parent then
            for i, child in ipairs(widget.parent.children) do
                if child == widget then table.remove(widget.parent.children, i); break end
            end
        end
        rawset(widget, "parent", value)
        if value then table.insert(value.children, widget) end
    elseif widget.kind == "ComboBox" and key == "SelectedIndex" then
        local index = tonumber(value) or -1
        local item = (widget.Items or {})[index + 1]
        local old = widget.properties.SelectedIndex
        widget.properties.SelectedIndex = item and index or -1
        widget.properties.Text = item and item.Value or ""
        if old ~= widget.SelectedIndex and widget.EventValueChanged then
            widget.EventValueChanged(widget, {})
        end
    elseif widget.kind == "ComboBox" and key == "Text" then
        widget.properties.SelectedIndex = -1
        for i, item in ipairs(widget.Items or {}) do
            if item.Value == value then widget.properties.SelectedIndex = i - 1; break end
        end
        widget.properties.Text = value or ""
    elseif widget.kind == "Picture" and key == "Text" then
        widget.properties.Text = value or ""
    elseif key == "Visible" then
        -- Native Gui converts an explicit assignment to bool. In particular, nil from an
        -- optional inventory flag must not restore the constructor's default visibility.
        widget.properties.Visible = not not value
    else
        widget.properties[key] = value
    end
end
methods.Size, methods.Location = vector(), vector()
methods.Visible, methods.Enable, methods.IsCapture = true, true, false
methods.ItemCount = 0
function methods:BringToFront()
    local parent = self.Parent
    if parent then self.Parent = nil; self.Parent = parent end
end
function methods:FindChild(name)
    for _, child in ipairs(self.children) do
        if child.name == name then return child end
        local found = child:FindChild(name)
        if found then return found end
    end
end
function methods:PlayAudio(event, stop)
    -- The original second argument stops the named event (used by the lucky draw scripts).
    if type(event) == "string" then request(stop and "audio_stop_effect" or "audio_effect", event) end
end
function methods:StopAudio(event) self:PlayAudio(event, true) end
local function clickAudio(widget)
    local event = widget.ClickAudio
    if event ~= false then widget:PlayAudio(event or "button") end
end
local particle = {}
function particle:SetEnable(enabled) self.enabled = enabled end
function particle:Reset() self.elapsed = 0 end
local function layoutMetrics(widget)
    local size, location = widget.Size, widget.Location
    local parent = widget.Parent
    if parent and widget.Dock then
        local dock, area = widget.Dock, parent.Size
        if (area.x == 0 or area.y == 0) and parent.Dock then area = layoutMetrics(parent) end
        if dock == "kDockCenter" then
            location = vector(math.floor((area.x - size.x) / 2), math.floor((area.y - size.y) / 2))
        elseif dock == "kDockTopCenter" or dock == "kDockBottomCenter" then
            local margin = widget.Margin or vector()
            local y = dock == "kDockTopCenter" and margin.y or area.y - size.y - margin.w
            location = vector(math.floor((area.x - size.x) / 2), y)
        elseif dock == "kDockFill" and size.x == 0 and size.y == 0 then
            local margin = widget.Margin or vector()
            size = vector(math.max(0, area.x - margin.x - margin.z), math.max(0, area.y - margin.y - margin.w))
            location = vector(margin.x, margin.y)
        elseif dock == "kDockTop" and size.x == 0 then
            local margin = widget.Margin or vector()
            size, location = vector(area.x - margin.x - margin.z, size.y), vector(margin.x, margin.y)
        elseif dock == "kDockBottom" and size.x == 0 then
            local margin = widget.Margin or vector()
            size = vector(area.x - margin.x - margin.z, size.y)
            location = vector(margin.x, area.y - size.y - margin.w)
        elseif dock == "kDockRight" and area.x > 0 and location.x == 0 and location.y == 0 then
            local margin = widget.Margin or vector()
            local reserved = 0
            for _, sibling in ipairs(parent.children) do
                if sibling == widget then break end
                if sibling.Dock == dock and sibling.Visible then
                    local inset = sibling.Margin or vector()
                    reserved = reserved + sibling.Size.x + inset.x + inset.z
                end
            end
            size = vector(size.x, size.y == 0 and area.y - margin.y - margin.w or size.y)
            location = vector(area.x - size.x - margin.z - reserved, margin.y)
        end
    end
    return size, location
end
function methods:ClientToScreen(position)
    local point, widget = vector(position), self
    while widget and widget.Parent do
        local _, location = layoutMetrics(widget)
        point = point + location
        widget = widget.Parent
    end
    return point
end
function methods:HideAllChatPair()
    for _, pair in ipairs(self.ChatPairs or {}) do
        if pair.WinChat then pair.WinChat.Visible = false end
    end
end
function methods:GetChatPairCount() return #(self.ChatPairs or {}) end
function methods:GetOriChatPairLocation(index) return vector(0, math.max(0, index) * self.Size.y) end
function methods:ClearMessage() self.Messages, self.Text = {}, "" end
function methods:AddMessage(channel, sender, message)
    self.Messages = self.Messages or {}
    local line = (sender and sender ~= "" and sender .. ": " or "") .. (message or "")
    self.Messages[#self.Messages + 1] = line
    if #self.Messages > 16 then table.remove(self.Messages, 1) end
    self.Text = table.concat(self.Messages, "\n")
end
function methods:CreateParticle(name)
    return setmetatable({name = name, elapsed = 0}, {__index = particle})
end
function methods:AddParticle(name, position, rotation)
    local resource = self:CreateParticle(name)
    resource.position, resource.rotation = position, rotation
    return resource
end
function methods:RemoveParticle(resource) resource:SetEnable(false) end
function methods:UpdateParticlePosition(resource, position) resource.position = position end
local header = {}
local openCombo
local function newWidget(kind, name)
    nextId = nextId + 1
    local widget = setmetatable({ kind = kind, name = name or "", id = nextId,
        children = {}, properties = {} }, widgetMeta)
    widgets[nextId] = widget
    if kind == "ModalControl" then
        widget.Size = gui.Size
        widget.RootPanel = newWidget("Window", "modal_root")
        widget.RootPanel.Parent = widget
    elseif kind == "NewAvtButton" then
        for i = 1, 2 do
            local key = "BriefControl_" .. i
            local layer = newWidget("Control", name .. "_" .. key)
            layer.Size, layer.Location = i == 1 and vector(56, 56) or vector(29, 29),
                i == 1 and vector(7, 7) or vector(36, 36)
            layer.BackgroundColor, layer.Parent = XRGB(255, 255, 255), widget
            widget[key] = layer
        end
        widget.BriefControl_2.Style, widget.BriefControl_2.Visible = "AvtButton.BC_2", false
    elseif kind == "ColorContainer" then
        widget.CurrentChannel, widget.ChannelColors = 0, {XRGB(128, 128, 128)}
        function widget:GetColorByID(index) return self.ChannelColors[index + 1] or XRGB(128, 128, 128) end
        local picker = newWidget("ColorPicker", name .. "_picker")
        picker.Size, picker.Location, picker.Parent = vector(148, 148), vector(174, 0), widget
        widget.CPicker = picker
        function picker:GetColor() return widget:GetColorByID(widget.CurrentChannel) end
        local channels = {}
        local function updatePicker(resetHue)
            local color = picker:GetColor()
            if resetHue then
                local r, g, b = color.r / 255, color.g / 255, color.b / 255
                local max, min = math.max(r, g, b), math.min(r, g, b)
                local delta = max - min
                if delta == 0 then picker.Hue = 30
                elseif max == r then picker.Hue = ((g - b) / delta % 6) * 60
                elseif max == g then picker.Hue = ((b - r) / delta + 2) * 60
                else picker.Hue = ((r - g) / delta + 4) * 60 end
            end
            picker.Text, picker.BackgroundColor = tostring(picker.Hue), color
            for i, button in ipairs(channels) do
                button.Visible = i <= #widget.ChannelColors
                button.BackgroundColor = widget:GetColorByID(i - 1)
                button.Image = Gui.Image(i == widget.CurrentChannel + 1
                    and "ui/skinF/skin_common_background15.tga" or "ui/skinF/skin_common_background14.tga", vector())
            end
        end
        for i = 1, 3 do
            local index = i - 1
            local button = newWidget("ColorSwatch", name .. "_channel_" .. i)
            local column, row = i == 3 and 1 or 0, i == 2 and 1 or 0
            button.Size, button.Location, button.Parent = vector(64, 64), vector(8 + column * 69, 10 + row * 69), widget
            button.EventClick = function() widget.CurrentChannel = index; updatePicker(true) end
            channels[i] = button
        end
        local function setChannels(self, ...)
            self.ChannelColors, self.CurrentChannel = {...}, 0
            updatePicker(true)
        end
        widget.SetChannelColor1, widget.SetChannelColor2, widget.SetChannelColor3 = setChannels, setChannels, setChannels
        local function clamp(v) return math.max(0, math.min(1, v)) end
        local function pick(self, first)
            local cursor = self.CurrentCursorPosition - self:ClientToScreen(vector(74, 74))
            local distance = math.sqrt(cursor.x ^ 2 + cursor.y ^ 2)
            if first then
                self.IsCapture = distance <= 74
                self.HueDrag = distance > 51
            end
            if not self.IsCapture then return end
            local color = self:GetColor()
            local max, min = math.max(color.r, color.g, color.b), math.min(color.r, color.g, color.b)
            local sat, value = max == 0 and 0 or (max - min) / max, max / 255
            if self.HueDrag then
                self.Hue = (math.deg(math.atan2(cursor.y, cursor.x)) + 120) % 360
            else
                sat, value = clamp(.5 + cursor.x / 96), clamp(.5 - cursor.y / 96)
            end
            local k = self.Hue / 60
            local function component(n)
                local t = (n + k) % 6
                return math.floor(255 * value * (1 - sat * math.max(0, math.min(t, 4 - t, 1))) + .5)
            end
            widget.ChannelColors[widget.CurrentChannel + 1] = XRGB(component(5), component(3), component(1))
            updatePicker(false)
            if self.EventColorChanged then self.EventColorChanged(self, {}) end
        end
        picker.EventMouseDown = function(self) pick(self, true) end
        picker.EventMouseMove = function(self) pick(self, false) end
        picker.EventMouseUp = function(self) pick(self, false); self.IsCapture = false end
        updatePicker(true)
    elseif kind == "LayerButton" then
        local function part(key, control, x, y, w, h, style)
            local child = newWidget(control, name .. "_" .. key)
            child.Location, child.Size = vector(x, y), vector(w, h)
            if style then child.Style = style end
            child.Parent, widget[key] = widget, child
        end
        part("NumberBG", "Control", 3, 9, 33, 38, "LayerButton.NumberBG")
        part("NumberText", "Label", 3, 9, 33, 38)
        widget.NumberText.TextAlign = "kAlignCenterMiddle"
        part("IconBG", "Control", 42, 4, 48, 48)
        part("IconStamp", "Control", 42, 4, 48, 48)
        part("IconShow", "Control", 42, 4, 48, 48)
        part("EditButton", "Button", 186, 7, 78, 42, "LayerButton.DeleteButton")
        part("DeleteButton", "Button", 270, 7, 78, 42, "LayerButton.DeleteButton")
    elseif kind == "ImageBrowser" then
        widget.LeftBtn, widget.RightBtn = newWidget("Button"), newWidget("Button")
        widget.LeftBtn.Parent, widget.RightBtn.Parent = widget, widget
        widget.CreatePicture = function(width, height, row, col)
            local picture = newWidget("Picture")
            picture.Style = widget.PictureStyle
            picture.Size = vector(width, height)
            picture.Location = vector((col - 1) * width, (row - 1) * height)
            return picture
        end
    end
    if kind == "NewMessagePanel" or kind == "MessagePanel" then
        widget.PopupMenu = newWidget("Menu")
    end
    if kind == "TabControl" or kind == "ComboBox" then widget.SelectedIndex = -1 end
    if kind == "ComboBox" then
        widget.EventClick = function(self) openCombo(self) end
    elseif kind == "CheckBox" then
        widget.EventClick = function(self)
            self.Check = not self.Check
            if self.EventCheckChanged then self.EventCheckChanged(self, {}) end
        end
    elseif kind == "Slider" then
        local function moveThumb(self)
            local thumb = self.ThumbSize or vector(22, 22)
            local travel = math.max(1, self.Size.x - thumb.x)
            local left = self:ClientToScreen(vector()).x
            local fraction = math.max(0, math.min(1, (self.CurrentCursorPosition.x - left - thumb.x / 2) / travel))
            local min, max = self.MinValue or 0, self.MaxValue or 100
            local value = min + fraction * (max - min)
            if self.IsInt then value = math.floor(value + 0.5) end
            if self.CurValue == value then return end
            self.CurValue = value
            if self.EventValueChange then self.EventValueChange(self, {}) end
        end
        widget.EventMouseDown = function(self) self.IsCapture = true; moveThumb(self) end
        widget.EventMouseMove, widget.EventMouseUp = moveThumb, moveThumb
    end
    if kind == "BuyBox" then
        widget.Size = vector(365, 130)
        widget.CmbPrice = newWidget("ComboBox", "CmbPrice")
        widget.BtnFriend = newWidget("Button", "BtnFriend")
        widget.TbFriend = newWidget("Textbox", "TbFriend")
        widget.BtnFriend.Visible, widget.TbFriend.Visible = false, false
        widget.BtnFriend.Text = GetUTF8Text("UI_lobby_friend")
        widget.BtnFriend.Location, widget.BtnFriend.Size = vector(195, 90), vector(75, 28)
        widget.TbFriend.Location, widget.TbFriend.Size = vector(15, 90), vector(175, 28)
        widget.TbFriend.Text, widget.TbFriend.BackgroundColor = "", ARGB(170, 51, 33, 26)
        widget.CmbPrice.Parent, widget.BtnFriend.Parent, widget.TbFriend.Parent = widget, widget, widget
    end
    if kind == "ListTreeView" or kind == "ListView" then
        widget.Columns = setmetatable({}, {__index = header})
        widget.RootItem = methods.CreateRootItem()
        widget.PopupMenu = newWidget("Menu")
    end
    return widget
end
function methods:Close()
    local parent = self.Parent
    if parent and parent.kind == "ModalControl" and parent.RootPanel == self then
        parent.Parent = nil
    end
    self.Parent = nil
    if self.kind == "Menu" and self.Opened then
        self.Opened = false
        if self.EventClose then self.EventClose(self, {}) end
    end
end
function methods:GroupIsEmpty() return #self.children == 0 end
function methods:RemoveAllGroup()
    for i = #self.children, 1, -1 do self.children[i].Parent = nil end
end
function methods:AddCurrency(icon, text)
    if self.CurrencyCount == 0 or not self.Currencies then self.Currencies = {} end
    self.Currencies[#self.Currencies + 1] = {Icon = icon, Text = text}
    self.CurrencyCount = #self.Currencies
end
function methods:SetBtnGiveState(visible) self.CanGive = visible end
function methods:RemoveAllPrice() self.Prices, self.PriceIndex = {}, 0 end
function methods:AddPrice(price)
    self.Prices = self.Prices or {}
    self.Prices[#self.Prices + 1] = price
end
local function column(widget, index)
    widget.Cells = widget.Cells or {}
    widget.Cells[index] = widget.Cells[index] or {}
    return widget.Cells[index]
end
function methods:SetIconRect(x, y, w, h) self.IconRect = vector(x, y, w, h) end
function methods:SetItemTextPadding(index, padding) column(self, index).TextPadding = padding end
function methods:SetItemText(index, text, color)
    local item = column(self, index)
    item.Text, item.TextColor = text, color
end
function header:SetAlign(index, align) if self[index + 1] then self[index + 1].TextAlign = align end end
function header:SetWidth(index, width) if self[index + 1] then self[index + 1].Width = width end end
function methods:DeleteColumns()
    for i = #self.Columns, 1, -1 do self.Columns[i] = nil end
end
function methods:GetDisplayPicture(row, col)
    self.Pictures = self.Pictures or {}
    local key = row .. ":" .. col
    local picture = self.Pictures[key]
    if not picture then
        local grid = self.DisplayRowAndCol
        local width, height = self.Size.x / math.max(1, grid.y), self.Size.y / math.max(1, grid.x)
        picture = self.CreatePicture(width, height, row, col)
        picture.Parent = self
        self.Pictures[key] = picture
    end
    return picture
end
function methods:AllPictureHL(on)
    for _, picture in pairs(self.Pictures or {}) do picture.Highlighted = on end
end
function methods:AddColumn(text, width, align)
    self.Columns = self.Columns or setmetatable({}, {__index = header})
    self.Columns[#self.Columns + 1] = {Text = text, Width = width, TextAlign = align}
end
local treeItem = {}
treeItem.__index = treeItem
function treeItem:GetText(column) return tostring(self.Cells[column] or "") end
function treeItem:SetText(column, text) self.Cells[column] = text end
function treeItem:AddSubItem(text) self.Cells[#self.Cells + 1] = text end
function treeItem:SetIcon(column, image) self.Icons[column] = image end
function treeItem:SetHoverIcon(column, image) self.HoverIcons[column] = image end
function treeItem:SetTextColor(column, color) self.Colors[column] = color end
function treeItem:SetHighLightTextColor(column, color) self.HighlightColors[column] = color end
local function newTreeItem(owner, text)
    return setmetatable({Parent = owner, Children = {}, Cells = {[0] = text}, Colors = {}, HighlightColors = {}, Icons = {}, HoverIcons = {}}, treeItem)
end
function methods.CreateRootItem() return newTreeItem(nil, "") end
function methods:AddItem(parent, text)
    if self.kind == "ListTreeView" then
        self.RootItem = self.RootItem or newTreeItem(nil, "")
        parent = parent or self.RootItem
        local item = newTreeItem(parent, text)
        table.insert(parent.Children, item)
        return item
    end
    self.Items = self.Items or {}
    local item = {Value = parent, Id = text, Enable = true}
    table.insert(self.Items, item)
    self.ItemCount = #self.Items
    local index = self.ItemCount - 1
    if self.kind == "TabControl" then
        if index == 0 then self.SelectedIndex = 0 end
        local tab = newWidget("Button", self.name .. "_tab_" .. index)
        item.Tab = tab
        tab.Text = parent
        tab.FontSize, tab.TextColor = self.FontSize, self.TextColor
        tab.Size = self.ItemSize or vector(100, 36)
        local padding = self.ItemPadding or vector()
        tab.Location = vector(padding.x + index * (tab.Size.x + (self.ItemSpace or 0)), padding.y)
        tab.ClickAudio = self.ClickAudio
        tab.EventClick = function()
            if self.SelectedIndex == index then return end
            self.SelectedIndex = index
            if self.EventSelectedChanged then self.EventSelectedChanged(self, {Trigger = "kTriggerMouse"}) end
        end
        tab.Parent = self
    end
    return index
end
local function sortTreeList(list)
    local sorter = list.TreeSort
    if not sorter then return end
    table.sort(list.RootItem.Children, function(a, b)
        if sorter.reverse then a, b = b, a end
        return sorter.compare(a, b, sorter.column)
    end)
end
function methods:SortColumnExt(columnIndex, reverse, compare)
    if type(compare) ~= "function" then return end
    self.TreeSort = {column = columnIndex, reverse = reverse, compare = compare}
    self.RenderTreeList = true
    sortTreeList(self)
end
function methods:DeleteAll()
    self.RootItem.Children = {}
    self.SelectedItem = nil
end
function methods:Ready()
    self.RenderTreeList = true
    sortTreeList(self)
end

function methods:SetVisible(index, visible)
    local item = self.Items and self.Items[index + 1]
    if item and item.Tab then item.Tab.Visible = visible end
end
function methods:SetText(index, text)
    local item = self.Items and self.Items[index + 1]
    if item and item.Tab then item.Tab.Text = text end
end
function methods:TextToIndex(text)
    for index, item in ipairs(self.Items or {}) do
        if item.Value == text then return index - 1 end
    end
    return -1
end
function methods:RemoveAll()
    for _, item in ipairs(self.Items or {}) do if item.Tab then item.Tab.Parent = nil end end
    self.Items, self.ItemCount = {}, 0
    if self.kind == "TabControl" then self.SelectedIndex = -1 end
    if self.kind == "ComboBox" then
        self.properties.SelectedIndex, self.properties.Text = -1, ""
    end
end
function methods:AddSeparator() return self:AddItem(nil, nil) end
function methods:GetId(index) return self.Items[index + 1].Id end
function methods:SetEnable(index, enable)
    local item = self.Items and self.Items[index + 1]
    if item then item.Enable = enable end
end
function methods:RemoveItemById(id)
    for index, item in ipairs(self.Items or {}) do
        if item.Id == id then
            table.remove(self.Items, index)
            self.ItemCount = #self.Items
            return
        end
    end
end
local activeMenu
function methods:Open()
    if self.kind == "Menu" then
        if activeMenu and activeMenu ~= self then activeMenu:Close() end
        activeMenu = self
        self.Opened = true
    end
    if self.EventOpen then self.EventOpen(self, {}) end
end
openCombo = function(combo)
    if combo.ItemCount == 0 then return end
    local menu = combo.Dropdown or newWidget("Menu")
    combo.Dropdown = menu
    menu:RemoveAll()
    for _, item in ipairs(combo.Items) do menu:AddItem(item.Value) end
    menu.EventClick = function(_, e) combo.SelectedIndex = e.Index end
    menu.Size = combo.Size
    menu.Location = combo:ClientToScreen(vector(0, combo.Size.y))
    menu:Open()
end
local function createWidget(kind, name, spec)
    return function(parent, vars)
        local widget = newWidget(kind, name)
        if vars then
            vars[#vars + 1] = widget
            if name then vars[name] = widget end
        end
        for key, value in pairs(spec) do
            if type(key) == "string" and key ~= "EventCreate" then widget[key] = value end
        end
        widget.Parent = spec.Parent or parent
        for _, createChild in ipairs(spec) do createChild(widget, vars) end
        if spec.EventCreate then spec.EventCreate(widget) end
        return widget
    end
end
local function widgetConstructor(kind)
    return function(name)
        if type(name) == "table" then return createWidget(kind, nil, name) end
        return function(spec) return createWidget(kind, name, spec) end
    end
end
local function image(path, border) return { path = path, border = border or vector() } end
constructors.Image, constructors.Icon, constructors.ProportionIcon = image, image, image
function constructors.TextureFont(path)
    local font = { path = path, glyphs = {} }
    function font:PushTextureChar(code, origin, size, advance)
        self.glyphs[code] = {origin.x, origin.y, size.x, size.y, advance}
    end
    return font
end
function constructors.Style(name)
    return function(style) styles[name] = style end
end
local function aligned(offset, available)
    if offset < -1 then return available + offset end
    if offset < 0 then return available * (1 + offset) end
    if offset <= 1 then return available * offset end
    return offset
end
function constructors.Align(widget, x, y)
    if not widget or not widget.Parent then return end
    local area, size = widget.Parent.Size, widget.Size
    widget.Location = vector(math.floor(aligned(x, area.x - size.x)), math.floor(aligned(y, area.y - size.y)))
end
function constructors.Create(parent, vars)
    vars = vars or {}
    local function create(spec, owner)
        for _, factory in ipairs(spec) do factory(owner, vars) end
        return vars
    end
    if type(parent) == "table" and getmetatable(parent) ~= widgetMeta then return create(parent, gui) end
    return function(spec) return create(spec, parent) end
end
function constructors.Clear(parent)
    if getmetatable(parent) == widgetMeta then
        while parent.FirstChild do parent.FirstChild.Parent = nil end
    elseif type(parent) == "table" then
        for _, widget in ipairs(parent) do widget.Parent = nil end
    end
end
Gui = setmetatable(constructors, { __index = function(self, kind)
    local constructor
    if kind:match("Skin$") then
        constructor = function(spec)
            if type(spec) == "table" then return spec end
            return function(skin) skins[spec] = skin; return skin end
        end
    else
        constructor = widgetConstructor(kind)
    end
    rawset(self, kind, constructor)
    return constructor
end })

-- Both names are used by scripts shipped in the PDE archives.
Gui.Gui = Gui

local state, phase
local pending, timers = {}, {}
local clock, backdrop = 0, nil
local function noop() end
local function enqueue(callback) pending[#pending + 1] = callback end
local function flush()
    for _ = 1, 96 do
        if not pending[1] then return end
        table.remove(pending, 1)()
    end
    error("Too many Lua requests in a frame")
end
local timerManager = {}
function timerManager:AddTimer(seconds)
    local period = math.max(seconds * 1000, 16)
    local timer = { interval = period, due = clock + period }
    timers[timer] = true
    return timer
end
function timerManager:RemoveTimer(timer) if timer then timers[timer] = nil end end
local function advanceTimers(now)
    clock = now
    local due = {}
    for timer in pairs(timers) do if timer.due <= now then due[#due + 1] = timer end end
    for _, timer in ipairs(due) do
        if timers[timer] then
            timer.due = now + timer.interval
            if timer.EventOnTimer then timer.EventOnTimer(timer, {}) end
        end
    end
end

function methods:Start()
    self:Stop()
    if self.Timer and self.Timer > 0 then
        self.ActiveTimer = timerManager:AddTimer(self.Timer)
        self.ActiveTimer.EventOnTimer = function()
            if self.EventOnTimer then self.EventOnTimer(self, {}) end
        end
    end
end
function methods:Stop()
    timerManager:RemoveTimer(self.ActiveTimer)
    self.ActiveTimer = nil
end

gui = newWidget("Root")
gui.Size = vector(1200, 900)
game = { version = version, ErrorMessage = "", TimerMgr = timerManager, online_time = 0,
    gmCtrl = {CheckPrivilege = function() return false end},
    PlayAudioMusic = function(_, track)
        local tracks = {[0] = "lobby", [4] = "battle_ready", [5] = "theme_room", [6] = "lobby_2"}
        local name = tracks[tonumber(track)]
        if name then request("audio_music", name) end
    end,
    CategoryGetVolume = function(_, category) return request("audio_get_volume", category) or 30 end,
    CategoryGetMute = function(_, category) return request("audio_get_mute", category) == true end,
    CategorySetVolume = function(_, category, value) if value then request("audio_volume", category, value) end end,
    CategorySetMute = function(_, category, mute) request("audio_mute", category, tostring(mute)) end,
    AddUTF8Text = function(_, key, value) if key then texts[key] = value end end }
config = { -- The Android surface does not expose the desktop display-mode controls.
    UserResolution = "", MSAA = 0, Anisotropy = 0, brightness = 0,
    Shadow = 0, ModelQuality = 0, ShaderQuality = 0, HDR = 0,
    GetDisplayModeCount = function() return 0 end,
    FillRefreshRate = function() return 0 end,
    CheckMultiSamplerType = function() return false end,
    CheckAnisotropy = function() return false end,
    GetNP = function() return -1 end, VictoryConnectMilitary = 0,
    SaveOther = function() end, SaveAudio = function() end, SaveGraphic = function() end,
    GetSlotKeyName = function(_, slot) return tostring(slot) end,
    BindAction = function(_, action, key) request("bind_game_action", action, key or "") end,
    SaveProfile = function(self) request("save_action_profile", self.ProfileStream or "") end }
bit = bit32 or bit
function ptr_new(class)
    assert(class == "Client.RoomInfoDesc", "Unsupported native class " .. tostring(class))
    return {room_name = "", use_password = 0, password = "", game_type = "kTeamDead", level_id = 0,
        max_client_num = 8, spawn_time = 3, join_halfway = true, check_balance = false,
        can_be_watched = 0, enter_limit = 0}
end
function ptr_cast(value, name)
    if value == state and name and name ~= "Client.State" and name ~= state.class then return nil end
    if name == "Gui.Window" and getmetatable(value) == widgetMeta and not value.kind:match("Window$") then return nil end
    return value
end
function GetUTF8Text(key) return texts[key] or key end
function GetMatchedUTF8Text(key)
    local id, raw = key:match("^([^,]+),(.*)$")
    local template = id and texts[id]
    if not template then return GetUTF8Text(key) end
    local arguments = {}
    for value in (raw .. ","):gmatch("(.-),") do arguments[#arguments + 1] = value end
    return (template:gsub("{(%d+)}", function(index) return arguments[tonumber(index) + 1] end))
end

-- The character-preview scene API retains the equipment state for the model backend.
local characterInfo = {}
function characterInfo:ClearPartString() self.parts = {} end
function characterInfo:SetAvatarPartString(part, value) self.parts[part] = value end
function characterInfo:GetAvatarPartString(part) return self.parts[part] or "" end
local function newCharacterInfo() return setmetatable({parts = {}}, {__index = characterInfo}) end
local avatar, otherAvatar, rankAvatar = newCharacterInfo(), newCharacterInfo(), newCharacterInfo()
local photoCards, staticCards = {}, {}
local function card(cards, index)
    cards[index] = cards[index] or newCharacterInfo()
    return cards[index]
end
local weaponDefinitions = {}
local function weaponDefinition(resource)
    if weaponDefinitions[resource] ~= nil then return weaponDefinitions[resource] end
    local definition
    local ok = pcall(function()
        local chunk = openScript("../weapon/" .. resource .. ".lua")
        if not chunk then return end
        local meshes = {}
        local weapon = setmetatable({ SetMesh = function(_, part, path) meshes[part] = path end },
            { __index = function() return noop end })
        setfenv(chunk, { weapon = weapon, texture = function(path) return path end,
            Vector2 = vector, Vector3 = vector, Vector4 = vector, pairs = pairs, ipairs = ipairs,
            math = math, string = string, tonumber = tonumber, tostring = tostring })
        chunk()
        if type(weapon.animation_set) == "string" then
            definition = { animation = weapon.animation_set, receiver = meshes.rv or meshes.body,
                muzzle = meshes.mz, skeleton = type(weapon.skeleton) == "string" and weapon.skeleton or "",
                sound = type(weapon.sound_name) == "string" and weapon.sound_name or "",
                hand = weapon.hand_bind_type == "kHandLeft" and "handweapon_l" or "handweapon_r" }
        end
    end)
    weaponDefinitions[resource] = ok and definition or false
    return weaponDefinitions[resource]
end
lg = { SetREId = function(self, id) self.resource = id end,
    SetWeapon = function(self, slot, resource)
        self.weapon = nil
        if slot == 0 or type(resource) ~= "string" or not resource:match("^[%w_%-]+$") then return end
        self.weapon = weaponDefinition(resource)
        self.weaponRevision = (self.weaponRevision or 0) + 1
    end,
    SetBG = function(_, path) backdrop = path end,
    GetREId = function(self) return self.resource or 0 end,
    SaveInfoToTag = function(self)
        local parts = {}
        for slot, value in pairs(self.previewParts or avatar.parts) do parts[slot] = value end
        self.savedParts = parts
    end,
    LoadInfoByTag = function(self)
        if not self.savedParts then return end
        avatar:ClearPartString()
        for slot, value in pairs(self.savedParts) do avatar.parts[slot] = value end
        self.previewParts = avatar.parts
    end,
    ResetVanRotation = function(self) self.rotation = 0 end,
    SetVanRotateSpeed = function(self, speed) self.rotationSpeed = speed end,
    SetShowWeapon = function(self, visible)
        local previous = self.showWeapon ~= false
        self.showWeapon = visible
        return previous
    end,
    GetOtherPlayerInfo = function() return otherAvatar end,
    UpdateOtherPlayerByInfoString = function(self) self.otherPreviewParts = otherAvatar.parts end,
    Clear_Other_Player_Independent_Trinket = function(self) self.otherTrinkets = {} end,
    Set_Other_Player_Independent_Trinket = function(self, part, resource)
        self.otherTrinkets = self.otherTrinkets or {}
        self.otherTrinkets[part] = resource
    end,
    GetRankPlayerInfo = function() return rankAvatar end,
    UpdateRankPlayerByInfoString = function(self)
        self.rankParts, self.rankWeapon = rankAvatar.parts, nil
    end,
    Set_Rank_Player_Independent_Trinket = function(self, slot, resource)
        self.rankTrinkets = self.rankTrinkets or {}
        self.rankTrinkets[slot] = resource ~= "" and resource or nil
    end,
    RankSetWeapon = function(self, slot, resource)
        if type(resource) ~= "string" or not resource:match("^[%w_%-]+$") or slot == 0 then return end
        self.rankWeapon = weaponDefinition(resource)
        self.rankWeaponRevision = (self.rankWeaponRevision or 0) + 1
    end,
    SetEquipmentPetInfo = function(self, key, grade) self.pet = {key, grade} end,
    GetCurrCharInfo = function() return avatar end, GetVanInfo = function() return avatar end,
    GetHeadPhotoInfo = function(_, index) return card(photoCards, index) end,
    GetStaticCardInfo = function(_, index) return card(staticCards, index) end,
    UpdateHeadPhotoByInfoString = function(_, index) local info = card(photoCards, index); info.revision = (info.revision or 0) + 1 end,
    UpdateStaticCardByInfoString = function(_, index, position) card(staticCards, index).position = position end,
    ClearPersonCardData = function(_, index) staticCards[index] = nil end,
    CopyStaticCard = function(_, from, to)
        local src, dst = card(staticCards, from), newCharacterInfo()
        for part, value in pairs(src.parts) do dst.parts[part] = value end
        staticCards[to] = dst
    end,
    PlayPoseAnimation = function(self, position) self.pose = position end,
    ClearVanInfo = function() avatar:ClearPartString() end,
    Clear_Independent_Trinket = function(self) self.trinkets = {} end,
    Set_Independent_Trinket = function(self, part, resource) self.trinkets[part] = resource end,
    UpdateVanByInfoString = function(self) self.previewParts = avatar.parts end,
    OnSelectChar = function(self, enabled) self.preview = enabled end,
    PlayAnim = function(self, animation) self.animation = animation end, trinkets = {} }

-- Keep the original appearance tuples used by the PDE renderer and the game server.
local workshopAvatar, workshopCards = newCharacterInfo(), {}
local workshopSingle, workshopLayers, workshopSaved = {}, {{}, {}, {}}, {{}, {}, {}}
local colorIndex = {4, 13, 8, 8, 31, 4, 4, 4, 4, 4, 4, 4, 4, 20, 19, 4, 4, 4}
local function workshopGroup(part)
    if part < 14 then return 1 end
    return part == 14 and 2 or 3
end
local function copyTuple(tuple)
    if not tuple then return nil end
    local out = {}
    for i, value in ipairs(tuple) do out[i] = value end
    return out
end
local function workshopLiteral(value)
    if type(value) == "string" then return string.format("%q", value) end
    if type(value) ~= "table" then return tostring(value) end
    local fields = {}
    for i, item in ipairs(value) do fields[i] = workshopLiteral(item) end
    return "{" .. table.concat(fields, ",") .. "}"
end
local function collectWorkshopParts()
    local parts = {}
    for part = 9, 18 do parts[part] = {} end
    for part, tuple in pairs(workshopSingle) do parts[part] = tuple end
    for group, layers in ipairs(workshopLayers) do
        for layer = 0, 7 do
            local tuple = layers[layer]
            if tuple then
                local part = tuple[2]
                if group ~= 2 then tuple[3] = layer end
                parts[part][#parts[part] + 1] = tuple
            end
        end
    end
    return parts
end
local function publishWorkshop()
    local parts = collectWorkshopParts()
    for part = 1, 18 do
        workshopAvatar.parts[part - 1] = workshopLiteral(parts[part] or {})
    end
    lg.previewParts = workshopAvatar.parts
end
local function rgb(color)
    local function byte(value) return math.floor(math.max(0, math.min(1, value)) * 255 + .5) end
    color = color or vector(.5, .5, .5)
    return byte(color.x), byte(color.y), byte(color.z)
end
local function withColors(tuple, channels, ...)
    local colors = {...}
    channels = math.max(0, math.min(3, tonumber(channels) or 0))
    local ci = colorIndex[tuple[2]]
    tuple[ci] = channels
    for channel = 0, 2 do
        local at = ci + 1 + channel * 3
        if channel < channels then
            tuple[at], tuple[at+1], tuple[at+2] = rgb(colors[channel + 1])
        else
            tuple[at], tuple[at+1], tuple[at+2] = 0, 0, 0
        end
    end
    return tuple
end
local function updateColor(tuple, color, channel)
    if not tuple then return end
    local ci = colorIndex[tuple[2]]
    if channel < 0 or channel >= tuple[ci] then return end
    local at = ci + 1 + 3 * channel
    tuple[at], tuple[at+1], tuple[at+2] = rgb(color)
    publishWorkshop()
end
local function updateSingle(tuple, channels, ...)
    local part = tuple[2]
    workshopSingle[part] = tuple[1] ~= "" and withColors(tuple, channels, ...) or nil
    publishWorkshop()
end
local function updateLayer(layer, tuple, channels, ...)
    local group = workshopGroup(tuple[2])
    workshopLayers[group][layer] = withColors(tuple, channels, ...)
    publishWorkshop()
end
local function normalizeAvatarTuple(tuple, part)
    if type(tuple) ~= "table" or type(tuple[1]) ~= "string" or tuple[1] == "" then return false end
    local channelIndex = colorIndex[part]
    local channels = tonumber(tuple[channelIndex])
    if not channels or channels < 0 or channels > 3 or channels % 1 ~= 0 then return false end
    for i = 3, channelIndex - 1 do
        local expected = part == 5 and i == 4 and "boolean"
            or part == 14 and i == 18 and "string" or "number"
        if type(tuple[i]) ~= expected then return false end
    end
    tuple[2], tuple[channelIndex] = part, channels
    for i = channelIndex + 1, channelIndex + 9 do
        tuple[i] = math.floor(math.max(0, math.min(255, tonumber(tuple[i]) or 0)) + .5)
    end
    return true
end
local function readAvatarPart(info, part)
    local raw = info:GetAvatarPartString(part - 1)
    local parsed = raw ~= "" and request("decode_lua_result", "item=" .. raw) or nil
    return parsed and parsed.item
end
local function loadWorkshopParts()
    workshopSingle, workshopLayers, workshopSaved = {}, {{}, {}, {}}, {{}, {}, {}}
    local occupied = {{}, {}, {}}
    for part = 1, 18 do
        local value = readAvatarPart(workshopAvatar, part)
        if part <= 8 then
            if normalizeAvatarTuple(value, part) then workshopSingle[part] = value end
        elseif type(value) == "table" then
            local group = workshopGroup(part)
            for _, tuple in ipairs(value) do
                if normalizeAvatarTuple(tuple, part) then
                    local layer = group ~= 2 and tonumber(tuple[3]) or nil
                    if not layer or layer < 0 or layer > 7 or layer % 1 ~= 0 or occupied[group][layer] then
                        layer = 0
                        while occupied[group][layer] do layer = layer + 1 end
                    end
                    if layer < 8 then
                        occupied[group][layer] = true
                        workshopLayers[group][layer] = tuple
                    end
                end
            end
        end
    end
    publishWorkshop()
end
local function avatarPartStruct(tuple, name)
    local ci = colorIndex[tuple[2]]
    local data = {res_name = tuple[1], tex_res_name = tuple[1], part_id = tuple[2],
        part_name = name, index_in_layer = tuple[3], num_of_channel = tuple[ci] or 0}
    function data:GetColorAtId(index)
        local i = ci + 1 + 3 * index
        return vector(tuple[i] / 255, tuple[i+1] / 255, tuple[i+2] / 255, 1)
    end
    local function vec(i) return vector(tuple[i], tuple[i+1], tuple[i+2], tuple[i+3]) end
    local part = tuple[2]
    if part >= 2 and part <= 4 then
        local i = name == "eye_r" and 8 or 3
        data.translate_x, data.translate_y, data.theta, data.scale_x, data.scale_y = unpack(tuple, i, i + 4)
    elseif part == 5 then
        data.i_id, data.empty, data.dual0 = tuple[3], tuple[4], vec(5)
        data.pos_l, data.rot_l, data.scale_l, data.hit_nor_l = vec(9), vec(12), tuple[16], vec(17)
        data.pos_r, data.rot_r, data.scale_r, data.hit_nor_r = vec(20), vec(23), tuple[27], vec(28)
    elseif part == 14 then
        data.pos, data.scale, data.normal, data.theta = vec(3), tuple[6], vec(7), tuple[10]
        data.van_pos, data.van_rot, data.animation_name, data.animation_time = vec(11), vec(14), tuple[18], tuple[19]
    elseif part == 15 then
        data.offset_pos, data.rot_quat, data.scale, data.dual0, data.hit_nor = vec(4), vec(7), tuple[11], vec(12), vec(16)
    end
    return data
end
-- The PDE character creator and workshop both serialize these native appearance accessors.
local function prepareAvatarSave(info, parts)
    info.skin_info = avatarPartStruct(parts[1] or {"onecolor_skin", 1, -1, 0})
    info.ear_info = parts[5] and avatarPartStruct(parts[5]) or nil
    local eye = parts[2] or {"onecolor_a", 2, .15, -.15, 0, 1, 1, -.15, -.15, 0, 1, 1, 0}
    local face = {avatarPartStruct(eye, "eye_l"), avatarPartStruct(eye, "eye_r")}
    local head, dresses, decals, movable, immobile = {}, {}, {}, {}, {}
    for part = 3, 4 do
        if parts[part] then face[#face + 1] = avatarPartStruct(parts[part]) end
    end
    for part = 6, 8 do
        if parts[part] then head[#head + 1] = avatarPartStruct(parts[part]) end
    end
    for part = 9, 18 do
        local items
        if part <= 13 then items = dresses
        elseif part == 14 then items = decals
        elseif part == 15 then items = movable
        else items = {}; immobile[part] = items end
        for _, tuple in ipairs(parts[part] or {}) do
            items[#items + 1] = avatarPartStruct(tuple)
        end
    end
    -- SaveSuit uses the dress array index as the saved layer, so enumerate in layer order.
    table.sort(dresses, function(a, b)
        if a.index_in_layer == b.index_in_layer then return a.part_id < b.part_id end
        return a.index_in_layer < b.index_in_layer
    end)
    local function register(items, count, get)
        info[count] = function() return #items end
        info[get] = function(_, index) return items[index + 1] end
    end
    register(face, "GetFaceAnimInfoArrCount", "GetFaceAnimInfoByID")
    register(head, "GetHeadPartTrinketInfoArrCount", "GetHeadPartTrinketByID")
    register(dresses, "GetDressInfoArrCount", "GetDressInfoByID")
    register(decals, "GetDecalInfoArrCount", "GetDecalInfoByID")
    register(movable, "GetMTrinketInfoArrCount", "GetMTrinketByID")
    function info:GetImmTrinketInfoArrCount(part) return #immobile[part] end
    function info:GetImmTrinketByID(part, index) return immobile[part][index + 1] end
end
function lg:UpdateVanInfo()
    local parts = {}
    for part = 1, 18 do
        local value = readAvatarPart(avatar, part)
        if part <= 8 then
            if normalizeAvatarTuple(value, part) then parts[part] = value end
        elseif type(value) == "table" then
            local layers = {}
            for _, tuple in ipairs(value) do
                if normalizeAvatarTuple(tuple, part) then layers[#layers + 1] = tuple end
            end
            parts[part] = layers
        end
    end
    prepareAvatarSave(avatar, parts)
end
ag = {
    GetVanInfo = function() return workshopAvatar end,
    ClearAllInfo = function()
        workshopSingle, workshopLayers, workshopSaved = {}, {{}, {}, {}}, {{}, {}, {}}
        publishWorkshop()
    end,
    UpdateVanByInfoString = loadWorkshopParts,
    UpdateVanInfo = function() prepareAvatarSave(workshopAvatar, collectWorkshopParts()) end,
    SetBaseBodyTex = function(_, part, resource, channels, ...) updateSingle({resource, part, -1}, channels, ...) end,
    SetBaseColor = function(self, color, channel)
        if not workshopSingle[1] then self:SetBaseBodyTex(1, "onecolor_skin", 1, color)
        else updateColor(workshopSingle[1], color, channel) end
    end,
    SetFace = function(_, part, resource, channels, ...)
        if resource == "onecolor_a" then resource = "" end
        local tuple = part == 2 and {resource, part, .15, -.14, 0, 1, 1, -.15, -.14, 0, 1, 1}
            or {resource, part, 0, 0, 0, 1, 1}
        local previous = workshopSingle[part]
        if previous then for i = 3, colorIndex[part] - 1 do tuple[i] = previous[i] end end
        updateSingle(tuple, channels, ...)
    end,
    SetEar = function(_, part, earId, resource, channels, ...)
        local tuple = {resource, part, tonumber(earId) or 0, false, 0, 0, 0, 1,
            .22, 1, 0, 0, 0, 0, 1, 1, 1, 0, 0, -.22, 1, 0, 0, 0, 0, 1, 1, -1, 0, 0}
        local previous = workshopSingle[part]
        if previous then for i = 5, 30 do tuple[i] = previous[i] end end
        updateSingle(tuple, channels, ...)
    end,
    SetHeadPart = function(_, part, resource, channels, ...) updateSingle({resource, part, -1}, channels, ...) end,
    SetFaceColor = function(_, part, color, channel) updateColor(workshopSingle[part], color, channel) end,
    SetEarColor = function(_, color, channel) updateColor(workshopSingle[5], color, channel) end,
    SetHeadPartColor = function(_, name, color, channel)
        updateColor(workshopSingle[({beard = 6, hair = 7, helmet = 8})[name]], color, channel)
    end,
    SetCloth = function(_, layer, part, resource, channels, ...) updateLayer(layer, {resource, part, layer}, channels, ...) end,
    SetDecal = function(self, layer, part, resource, channels, ...)
        local tuple = copyTuple(workshopLayers[2][layer]) or {resource, part, 0, .68, .18, 10,
            0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, "tidle", 0}
        tuple[1], self.decalIndex = resource, layer
        updateLayer(layer, tuple, channels, ...)
    end,
    SetMoveableTrinket = function(self, layer, part, resource, channels, ...)
        local tuple = copyTuple(workshopLayers[3][layer])
        if not tuple or tuple[2] ~= part then
            tuple = {resource, part, layer, .15, 1.19, .12, 0, 0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 1}
        end
        tuple[1], self.trinketIndex = resource, layer
        updateLayer(layer, tuple, channels, ...)
    end,
    SetImmovableTrinket = function(self, layer, part, resource, channels, ...)
        self.trinketIndex = layer
        updateLayer(layer, {resource, part, layer}, channels, ...)
    end,
    SetClothColor = function(_, layer, color, channel) updateColor(workshopLayers[1][layer], color, channel) end,
    SetDecalColor = function(_, layer, color, channel) updateColor(workshopLayers[2][layer], color, channel) end,
    SetMoveableTrinketColor = function(_, name, color, channel)
        updateColor(workshopLayers[3][tonumber(name:sub(9))], color, channel)
    end,
    SetImmovableTrinketColor = function(_, name, color, channel)
        updateColor(workshopLayers[3][tonumber(name:sub(9))], color, channel)
    end,
    SetDecalCurrEditIndex = function(self, layer) self.decalIndex = layer end,
    SetCurrTrinketEditIndex = function(self, layer) self.trinketIndex = layer end,
    DragLayer = function(_, group, from, delta)
        local layers = workshopLayers[group]
        local dest = math.max(0, math.min(7, from + delta))
        local tuple = layers[from]
        if from < dest then for layer = from, dest - 1 do layers[layer] = layers[layer + 1] end
        elseif from > dest then for layer = from, dest + 1, -1 do layers[layer] = layers[layer - 1] end end
        layers[dest] = tuple
        workshopSaved[group] = {}
        publishWorkshop()
    end,
    GetStaticCardInfo = function(_, index) return card(workshopCards, index) end,
    ClearPersonCardData = function(_, index) workshopCards[index] = nil end,
    UpdateStaticCardByInfoString = function(_, index, pose) card(workshopCards, index).position = pose end,
    UpdateStaticCardByVan = function(_, index, pose)
        local info = card(workshopCards, index)
        info:ClearPartString()
        for part, value in pairs(workshopAvatar.parts) do info.parts[part] = value end
        info.position = pose
    end,
    SetLookAtAvatarPart = function(self, part) self.lookAt = part end,
    SetCurrEditPart = function(self, part) self.editPart = part end,
    SetCurrEditState = function(self, mode) self.editState = mode end,
    SetShowCtrlMesh = function(self, enabled) self.showControlMesh = enabled end,
    SetCurrFaceAnimEditPartID = function(self, part) self.facePart = part end,
    SetIdleAnimation = function(self, key) self.idle = key end,
    PlayAnim = function(_, key) lg:PlayAnim(key) end,
    PlayPoseAnimation = function(_, position) lg:PlayPoseAnimation(position) end,
}
for group, names in ipairs({{"Dress", "Cloth"}, {"Decal", "Decal"}, {"Trinket", "Trinket"}}) do
    local index = group
    ag["Save" .. names[1] .. "Data"] = function(_, layer)
        workshopSaved[index][layer] = copyTuple(workshopLayers[index][layer]) or false
    end
    ag["Load" .. names[1] .. "Data"] = function(_, layer)
        local saved = workshopSaved[index][layer]
        if saved ~= nil then
            workshopLayers[index][layer] = copyTuple(saved)
            workshopSaved[index][layer] = nil
            publishWorkshop()
        end
    end
    ag["Delete" .. names[2]] = function(_, layer)
        workshopLayers[index][layer], workshopSaved[index][layer] = nil, nil
        publishWorkshop()
    end
end

-- Platform dialogs are requested by the original handlers and return to the same Lua VM.
local dialogCallbacks, nextDialog = {}, 0
local function dialog(text, label, accept, cancelLabel, cancel)
    nextDialog = nextDialog + 1
    local id = nextDialog
    dialogCallbacks[id] = { accept, cancel }
    request("dialog", id, text, label or "", cancelLabel or "")
    return { Close = function() dialogCallbacks[id] = nil; request("close_dialog", id) end }
end
local waiter
MessageBox = { Show = dialog,
    ShowError = function(text) return dialog(text, GetUTF8Text("button_common_OK")) end,
    ShowWithConfirmCancel = function(text, accept, cancel)
        return dialog(text, GetUTF8Text("button_common_OK"), accept, GetUTF8Text("button_common_Cancel"), cancel)
    end,
    ShowWaiter = function(text) waiter = text end,
    CloseWaiter = function() waiter = nil end }

rpc = {}
function rpc.load_result(text)
    local result, err = request("decode_lua_result", text)
    if not result then error(err, 2) end
    return result
end
function rpc.clear() pending = {} end
local function normalizeTrinketResources(equips)
    if type(equips) ~= "table" then return end
    for _, item in pairs(equips) do
        if type(item) == "table" and type(item.resource) == "string" then
            local wing = item.resource:match("^(wing%d+)_indie$")
            if wing then item.resource = "'" .. item.resource .. "','" .. wing .. "','" .. wing .. "'" end
        end
    end
end

local function syncEquippedTrinkets(equips)
    if type(equips) ~= "table" then return end
    lg:Clear_Independent_Trinket()
    for _, item in pairs(equips) do
        if type(item) == "table" and item.type and type(item.resource) == "string" then
            lg:Set_Independent_Trinket(tonumber(item.type) or item.type, item.resource)
        end
    end
end

function rpc.safecall(name, values, callback, failure)
    local args = { "rpc", name }
    for key, value in pairs(values or {}) do
        if type(value) == "boolean" then value = value and "true" or "false" end
        args[#args + 1], args[#args + 2] = key, value
    end
    enqueue(function()
        local data, err = request(unpack(args))
        if data and not data.error then
            if type(data.player) == "table" then normalizeTrinketResources(data.player.equips) end
            normalizeTrinketResources(data.equips)
            if name == "player_list" then
                for _, role in pairs(data.characters or {}) do normalizeTrinketResources(role.equips) end
            end
            if callback then callback(data) end
            if name == "player_detail" and type(data.player) == "table" then
                syncEquippedTrinkets(data.player.equips)
            elseif name == "player_unequip" and (data.ok == 1 or data.ok == true) and values and values.equip_type then
                lg.trinkets[tonumber(values.equip_type) or values.equip_type] = nil
            end
        else
            if failure then failure() end
            MessageBox.CloseWaiter()
            MessageBox.ShowError(GetMatchedUTF8Text(tostring((data and data.error) or err)))
        end
    end)
end

local function changeState(name, className)
    loadedScripts[name .. ".lua"] = nil
    if state and state.EventLeave then state.EventLeave() end
    Gui.Clear(gui)
    gui.EventSizeChanged, gui.EventEscPressed, gui.EventConfirmClose = nil, nil, nil
    timers, backdrop, phase = {}, nil, name
    lg.previewParts, lg.otherPreviewParts, lg.animation = nil, nil, nil
    lg.rankParts, lg.rankTrinkets, lg.rankWeapon = nil, nil, nil
    lg.weapon, lg.showWeapon = nil, nil
    lg.rotation, lg.rotationSpeed = 0, 0
    if name == "login" or name == "state_select_character" then
        staticCards, workshopCards = {}, {}
    end
    if activeMenu then activeMenu:Close(); activeMenu = nil end
    state = { class = className }
    game.CurrentState = state
    if name == "login" or name == "state_select_character" then
        request("audio_music", "character_selection")
    elseif name == "state_lobby" then
        game.IsjoinedBattle = 0
        game:PlayAudioMusic(0)
    end
end
local roomSortFields = {[0] = "RoomUid", [1] = "RoomState", [2] = "RoomName", [3] = "HostName",
    [5] = "CanBeWatched", [6] = "GameType", [7] = "CurrentClientNum"}
local function roomListLess(a, b, col)
    local lhs, rhs = a.Tag, b.Tag
    if not lhs or not rhs then return a:GetText(col) < b:GetText(col) end
    local key = roomSortFields[col]
    local x, y = lhs[key], rhs[key]
    if x == nil or y == nil then x, y = a:GetText(col), b:GetText(col) end
    if x == y then return lhs.RoomUid < rhs.RoomUid end
    return x < y
end
local Match = {}
local matchViewport = gui.Size
local function prepareMatchMap(levelCode)
    local chunk = assert(openScript("/mesh/scene/" .. levelCode .. "/script.lua"), "缺少对局地图 " .. levelCode)
    local objects, physics, info = {}, {}, {near = .05, far = 500, sky = {.5, .5, .5}}
    local function instance(name, position, rotation)
        position, rotation = position or vector(), rotation or vector(0, 0, 0, 1)
        return table.concat({name, position.x, position.y, position.z, rotation.x, rotation.y, rotation.z, rotation.w}, "|")
    end
    local function add(_, name, position, rotation)
        objects[#objects + 1] = instance(name, position, rotation)
    end
    local level = {
        AddMesh = add, AddEdgeMesh = add, AddFlagStickMesh = add,
        AddPhysx = function(_, name, position, rotation)
            physics[#physics + 1] = instance(name, position, rotation)
        end,
        AddAnimationMesh = function(self, name, _, _, _, position, rotation) add(self, name, position, rotation) end,
        SetMapTexture = function(_, path) info.mapTexture = path end,
        SetMapInfo = function(_, x, z, width, height) info.mapBounds = {x, z, width, height} end,
        SetNear = function(_, value) info.near = value end,
        SetFar = function(_, value) info.far = value end,
        SetAmbienceAudio = function(_, name) info.ambience = name and name:match("([^/]+)$") end,
    }
    local environment = setmetatable({level = setmetatable(level, {__index = function() return noop end}),
        cg = setmetatable({}, {__index = function() return noop end}), Quaternion = vector}, {__index = _G})
    setfenv(chunk, environment)()
    local args = {"battle_prepare", levelCode, info.near, info.far, info.sky[1], info.sky[2], info.sky[3]}
    args[#args + 1] = table.concat(objects, "\n")
    args[#args + 1] = table.concat(physics, "\n")
    local ok, err = request(unpack(args))
    if not ok then error(err, 0) end
    return info
end

local function firstMatchWeapon(data)
    local equipment = data.equipment or {}
    for slot = 1, 12 do
        if equipment[slot] and equipment[slot].type == 2 then return slot, equipment[slot] end
    end
end

-- The native HUD anchors against the entire viewport. Keep its PDE art at a
-- uniform scale while the viewport expands to fit the Android surface.
local function matchHud(match)
    local function control(kind, name, x, y, w, h, asset, parent)
        local widget = newWidget(kind, name)
        widget.Location, widget.Size = vector(x, y), vector(w, h)
        if asset then widget.Image = Gui.Image("ui/ingamef/" .. asset .. ".tga") end
        widget.Parent = parent or gui
        return widget
    end
    local function label(name, x, y, w, h, size, parent, color)
        local widget = control("Label", name, x, y, w, h, nil, parent)
        widget.FontSize, widget.TextAlign, widget.TextColor = size, "kAlignCenterMiddle", color or XRGB(255, 255, 255)
        return widget
    end
    local function group(name, w, h)
        return control("Control", name, 0, 0, w, h)
    end
    local function acceptInput()
        for _, child in ipairs(gui.children) do
            if child.kind == "ModalControl" and child.Visible then return false end
        end
        return match.acceptInput and not state.EscHasFocus
    end
    local margin = 16
    local area = group("battle_camera_touch", gui.Size.x, gui.Size.y)
    area.EventMouseDown = function(self, e)
        if acceptInput() then match.drag, self.IsCapture = e.CursorScreenPosition, true end
    end
    area.EventMouseMove = function(self, e)
        if not self.IsCapture or not match.drag or not acceptInput() then return end
        local point = e.CursorScreenPosition
        if point.x == match.drag.x and point.y == match.drag.y then return end
        local sensitivity = config.Sensitivity or 1
        match.orbit = match.orbit + (point.x - match.drag.x) * .007 * sensitivity
        match.pitch = math.max(-1.15, math.min(1.15, match.pitch + (point.y - match.drag.y) * .009 * sensitivity))
        match.drag = point
        request("battle_view", match.orbit, match.pitch)
        match.updateMinimap(match.data)
    end
    area.EventMouseUp = function(self, e)
        if e.CursorScreenPosition then self:EventMouseMove(e) end
        self.IsCapture, match.drag = false, nil
    end

    local scores = group("battle_scores", 280, 76)
    control("Picture", "battle_score_bar", 46, 22, 188, 32, "skin_ingame_skill_bg02", scores)
    local badge = control("Picture", "battle_mode", 121, 4, 38, 38, nil, scores)
    badge.Image = IconsF and IconsF.GameTypeIcons and IconsF.GameTypeIcons[match.data.mode]
    control("Picture", "battle_timer_bg", 92, 39, 96, 24, "skin_ingame_skill_bg02", scores)
    control("Picture", "battle_time_caption", 101, 44, 29, 14, "skin_ingame_timeicon_bg", scores)
    -- The 76×103 score textures have their visible circle centered at y=65.
    control("Picture", "battle_red_bg", 0, -27, 76, 103, "skin_ingame_timebg_redicon", scores)
    control("Picture", "battle_blue_bg", 204, -27, 76, 103, "skin_ingame_timebg_blueicon", scores)
    local red = label("battle_score_red", 0, 0, 76, 76, 29, scores, XRGB(255, 212, 87))
    local blue = label("battle_score_blue", 204, 0, 76, 76, 29, scores)
    local time = label("battle_time", 132, 39, 46, 24, 14, scores)

    local status = group("battle_map_status", 158, 181)
    local ping = label("battle_ping", 0, 0, status.Size.x, 19, 14, status)
    if match.info.mapTexture then
        local map = control("MatchMinimap", "battle_minimap", 0, 23, 158, 158, nil, status)
        map.Image = Gui.Image(match.info.mapTexture)
        control("Picture", "battle_minimap_frame", 0, 23, 158, 158, "small_map_mask02", status)
        match.minimap = map
    end
    local menu = control("Button", "battle_menu", margin, margin, 78, 32)
    menu.Skin, menu.Text = SkinF.select_character_038, GetUTF8Text("button_common_Setting")
    menu.EventClick = function() if gui.EventEscPressed then gui.EventEscPressed(gui, {}) end end

    local health = group("battle_hp_panel", 175, 79)
    control("Picture", "battle_health_bg", 43, 42, 132, 37, "skin_ingame_timebg_red", health)
    control("Picture", "battle_heart_fill", 0, 0, 79, 79, "skin_ingame_heart_row", health)
    control("Picture", "battle_heart", 0, 0, 79, 79, "skin_ingame_heart02", health)
    control("Picture", "battle_health_caption", 86, 51, 22, 19, "skin_ingame_heart", health)
    local hp = label("battle_health", 109, 42, 55, 37, 22, health)
    local shield = label("battle_shield", 78, 17, 94, 26, 16, health, XRGB(152, 218, 255))
    local rounds = group("battle_ammo_panel", health.Size.x, health.Size.y)
    control("Picture", "battle_ammo_bg", 0, 42, 132, 37, "skin_ingame_timebg_red", rounds)
    control("Picture", "battle_ammo_ring", 96, 0, 79, 79, "skin_ingame_skill_bg03", rounds)
    control("Picture", "battle_ammo_icon", 111, 15, 49, 49, "skin_ingame_icon_ammobg_row", rounds)
    local ammo = label("battle_ammo", 8, 42, 80, 37, 22, rounds)

    local slots, keyLabels = {}, {"1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "−", "="}
    local slotSide, gap = 49, 5
    local hotbar = group("battle_hotbar", #keyLabels * (slotSide + gap) - gap, slotSide)
    for i = 1, 36 do
        local column, row = (i - 1) % 12, math.floor((i - 1) / 12)
        local x = column * (slotSide + gap)
        local y = -row * (slotSide + gap)
        local key = keyLabels[i] or tostring(i)
        local button = control("Picture", "battle_slot_" .. i, x, y, slotSide, slotSide, "skin_ingame_skill_bg", hotbar)
        local icon = control("Picture", "battle_slot_icon_" .. i, x + 4, y + 4, slotSide - 8, slotSide - 8, nil, hotbar)
        local selected = control("Picture", "battle_slot_selected_" .. i, x, y, slotSide, slotSide,
            "skin_ingame_skill_bg_light", hotbar)
        local keyLabel = label("battle_slot_key_" .. i, x + 2, y + slotSide - 15, 17, 13, 11, hotbar)
        keyLabel.Text = key
        local counter = label("battle_slot_count_" .. i, x + slotSide - 23, y + slotSide - 16, 20, 14, 13, hotbar)
        local cooldown = label("battle_slot_cooldown_" .. i, x, y + 5, slotSide, 34, 19, hotbar)
        local slotIndex = i
        slots[i] = {icon = icon, selected = selected, button = button, key = keyLabel, counter = counter,
            cooldown = cooldown, select = function()
                if acceptInput() then match.useSlot(slotIndex) end
            end}
    end
    local function showSlotStatus(i, slot, item)
        slot.counter.Visible = item ~= nil and item.type == 3
        slot.counter.Text = slot.counter.Visible and tostring(item.ammo) or ""
        local remaining = (match.readyAt[i] or 0) - clock
        local pending = (match.pending[i] or 0) > clock
        slot.cooldown.Text = pending and "…" or remaining > 0 and tostring(math.ceil(remaining / 1000)) or ""
        slot.cooldown.Visible = slot.button.Visible and slot.cooldown.Text ~= ""
    end
    function match.updateSlots()
        local equipment = match.data.equipment or {}
        for i, slot in ipairs(slots) do
            if slot.button.Visible then showSlotStatus(i, slot, equipment[i]) end
        end
    end

    local stick = control("BattleStick", "battle_stick", 0, 0, 148, 148)
    local jump = control("BattleJump", "battle_jump", 0, 0, 95, 95)
    local fire = control("BattleFire", "battle_fire", 0, 0, 105, 105)
    local reload = control("BattleReload", "battle_reload", 0, 0, 91, 91)
    reload.EventClick = function()
        if not acceptInput() or match.reloading then return end
        local started, err = request("battle_reload")
        if err then MessageBox.ShowError(err) end
        if started then match.reloading = true end
    end
    local fly = control("BattleFlight", "battle_flight", 0, 0, 91, 91)
    fly.EventClick = function()
        if acceptInput() then request("battle_fly") end
    end
    local reticle = label("battle_reticle", 0, 0, 24, 24, 22, gui)
    reticle.Text = "+"
    state.EventAndroidInput = function(buttons, eventTime)
        request("battle_input", acceptInput() and buttons or -1, eventTime or clock)
    end
    state.EventAndroidMovement = function(now)
        if not acceptInput() then request("battle_input", -1) end
        if match.acceptInput then
            local position, err = request("battle_tick", now)
            if err then match.motionError = err
            elseif position then
                if position.weaponSound and position.weaponSound ~= "" then
                    request("audio_weapon", position.weaponSound, "true")
                end
                match.flying = position.flying
                if position[1] then
                    match.position = position
                    match.updateMinimap(match.data)
                end
                if position.ammo ~= nil then
                    match.ammunition, match.reloading = position.ammo, position.reloading
                    ammo.Text = tostring(position.ammo)
                end
            end
            match.updateSlots()
        end
    end
    function match.layoutHud()
        local width, height = gui.Size.x, gui.Size.y
        area.Size, area.IsCapture, match.drag = gui.Size, false, nil
        scores.Location = vector((width - scores.Size.x) / 2, margin)
        status.Location = vector(width - status.Size.x - margin, margin)
        health.Location = vector(margin, height - health.Size.y - margin)
        rounds.Location = vector(width - rounds.Size.x - margin, height - rounds.Size.y - margin)
        hotbar.Location = vector((width - hotbar.Size.x) / 2, height - hotbar.Size.y - margin)
        local controlsBottom = height - margin - health.Size.y - 28
        stick.Location = vector(margin + 10, controlsBottom - stick.Size.y)
        jump.Location = vector(width - margin - 20 - jump.Size.x, controlsBottom - jump.Size.y)
        fire.Location = vector(width - margin - 15 - fire.Size.x, jump.Location.y - fire.Size.y - 24)
        reload.Location = vector(jump.Location.x - reload.Size.x - 24, controlsBottom - reload.Size.y)
        fly.Location = vector(reload.Location.x, fire.Location.y + (fire.Size.y - fly.Size.y) / 2)
        reticle.Location = vector((width - reticle.Size.x) / 2, (height - reticle.Size.y) / 2)
    end
    match.layoutHud()
    state.EventAndroidInputVisibility = function()
        local visible = acceptInput() and true or false
        if stick.Visible and not visible then request("battle_input", -1) end
        stick.Visible, jump.Visible = visible, visible
        local canAttack = visible and match.weaponSlot ~= nil
        fire.Visible, reticle.Visible = canAttack, canAttack
        local weapon = (match.data.equipment or {})[match.weaponSlot]
        reload.Visible = canAttack and weapon and weapon.ammo > 0 and weapon.subtype ~= 10 or false
        reload.Text = match.reloading and "换弹中" or "换弹"
        fly.Visible = visible and match.backDevice
        fly.Text = match.flying and "降落" or "飞行"
    end
    match.updateMinimap = function(data)
        if not match.minimap or not match.info.mapBounds then return end
        local bounds = match.info.mapBounds
        if bounds[3] == 0 or bounds[4] == 0 then return end
        local x, z = data.x, data.z
        if match.position then x, z = match.position[1], match.position[2] end
        match.minimap.Text = table.concat({.5 + (x - bounds[1]) / bounds[3],
            .5 + (z - bounds[2]) / bounds[4], data.yaw + match.orbit}, ",")
    end
    return function(data)
        local activeSlot = match.weaponSlot
        local equipment = data.equipment or {}
        local weapon = equipment[activeSlot]
        for i, slot in ipairs(slots) do
            local item = equipment[i]
            local resource = item and item.resource or nil
            if slot.resource ~= resource then
                slot.icon.Image = resource and IconsF.GetLobbySlotIcon(resource) or nil
                slot.resource = resource
            end
            slot.button.Visible = i <= 12 or resource ~= nil
            slot.key.Visible = slot.button.Visible
            slot.icon.Visible = resource ~= nil
            local usable = item and ((item.type == 2 and i <= 12) or (item.type == 1 and item.usable)
                or (item.type == 3 and item.ammo > 0))
            slot.button.EventClick = usable and slot.select or nil
            slot.selected.Visible = i == activeSlot
            showSlotStatus(i, slot, item)
        end
        local showAmmo = weapon ~= nil and weapon.ammo >= 0
        rounds.Visible = showAmmo
        ammo.Text = showAmmo and tostring(match.ammunition or weapon.ammo) or ""
        local elapsed = math.floor(data.time or 0)
        red.Text, blue.Text = string.format("%02d", data.red or 0), string.format("%02d", data.blue or 0)
        time.Text = string.format("%02d:%02d", math.floor(elapsed / 60), elapsed % 60)
        hp.Text = tostring(data.health or 0)
        shield.Visible = (data.shield or 0) > 0
        shield.Text = shield.Visible and ("护盾 " .. data.shield) or ""
        ping.Text = data.ping and ("Ping: " .. data.ping .. " ms") or ""
        match.updateMinimap(data)
    end
end

function Match.open(data, onQuit)
    local match = {data = data, orbit = 0, pitch = 0, appearance = lg.previewParts or avatar.parts,
        readyAt = {}, pending = {}, actionRevisions = {}, activeEffects = {}, placedSkills = {},
        saved = {state = state, phase = phase, backdrop = backdrop, children = {},
            viewport = gui.Size, locationChanged = ComFuc.locationChanged,
            sizeChanged = gui.EventSizeChanged, esc = gui.EventEscPressed, confirm = gui.EventConfirmClose}}
    for _, child in ipairs(gui.children) do table.insert(match.saved.children, child) end
    Gui.Clear(gui)
    gui.EventSizeChanged, gui.EventEscPressed, gui.EventConfirmClose = nil, onQuit, nil
    phase, backdrop = "state_game_loading", nil
    state = {class = "Client.StateGameLoading", map_name = data.level, gameMode = data.mode, Progress = .15}
    game.CurrentState = state
    loadedScripts["state_game_loading.lua"] = nil
    local originalLoadingMap = Icons.GetLoadingMap
    Icons.GetLoadingMap = function(mapName, mode)
        local image = "/ui/MapsAndBG/Loading/skinD_loadingMap_" .. mapName:lower() .. ".dds"
        return request("battle_has_image", image) and Gui.Image(image) or originalLoadingMap(mapName, mode)
    end
    local ok, err = pcall(require, "state_game_loading.lua")
    Icons.GetLoadingMap = originalLoadingMap
    if not ok then return match, err end
    if state.EventProgressMove then state.EventProgressMove() end
    return match
end

function Match.load(match)
    match.info = prepareMatchMap(match.data.level)
    state.Progress = .9
    if state.EventProgressMove then state.EventProgressMove() end
end

local function trinketDevice(trinkets)
    for _, resource in pairs(trinkets or {}) do
        if type(resource) == "string" and resource:lower():match("wing%d+") then return resource end
    end
    return ""
end

local function matchDevice(data)
    local device = data.backDevice or {}
    local resource = device.model and (device.model .. "," .. device.animation) or trinketDevice(lg.trinkets)
    return resource, device.motion or {}
end

local function backDeviceKey(data)
    local resource, motion = matchDevice(data)
    return resource .. ":" .. table.concat(motion, ",")
end

function Match.spawn(match, data, onQuit, reposition, slot)
    local parts = {}
    for i = 0, 17 do parts[#parts + 1] = (match.appearance[i] or ""):gsub("%z", "") end
    local item = (data.equipment or {})[slot]
    local weapon = item and weaponDefinition(item.resource) or {}
    if slot then
        local sent, err = request("room_game", "weapon", slot)
        if not sent then error(err or "武器切换失败", 0) end
    end
    local deviceKey = backDeviceKey(data)
    if deviceKey ~= match.deviceKey then
        local resource, motion = matchDevice(data)
        if resource == "" then request("battle_device")
        else request("battle_device", resource, unpack(motion)) end
        match.deviceKey = deviceKey
    end
    local status, err = request("battle_spawn", table.concat(parts, "\0"), data.x, data.y, data.z, data.yaw,
        match.orbit, match.pitch, matchViewport.x / matchViewport.y, weapon.animation or "", weapon.receiver or "",
        weapon.muzzle or "", weapon.hand or "", tostring(reposition), slot or 0,
        item and item.ammo or -1, item and item.cooldown or .18, item and item.resource or "",
        item and (item.fireTime or .18) or .18, item and item.subtype or 0, weapon.sound or "", weapon.skeleton or "")
    if not status then error(err, 0) end
    match.weaponSlot, match.weaponResource, match.weaponCapacity = slot, item and item.resource, item and item.ammo
    match.ammunition, match.reloading = status.ammo, status.reloading
    match.backDevice = status.backDevice
    if status.weaponSound and status.weaponSound ~= "" then request("audio_weapon", status.weaponSound, "false") end
    if reposition then match.flying = false end
    if reposition then match.position = nil end
    if not match.updateHud then
        if state.EventLeave then state.EventLeave() end
        Gui.Clear(gui)
        phase = "state_game_main"
        gui.Size = matchViewport
        ComFuc.locationChanged = (gui.Size.x - 1200) / 2
        state = {class = "Client.StateMainGame", EscHasFocus = false, gameMode = data.mode,
            IsNovice = function() return data.mode == "kNovice" end,
            Is_PVPMode = function() return data.mode ~= "kBoss" end,
            GetMatching = function() return false end, GetIsGM = function() return false end,
            Quit = onQuit, FinishNovice = onQuit}
        game.CurrentState = state
        loadedScripts["state_game_main.lua"] = nil
        require("state_game_main.lua")
        match.updateHud = matchHud(match)
        match.useSlot = function(selected)
            local item = (match.data.equipment or {})[selected]
            if not item then return end
            if item.type == 2 then
                if selected == match.weaponSlot or selected > 12 then return end
                local ok, err = pcall(Match.spawn, match, match.data, onQuit, false, selected)
                if not ok then MessageBox.ShowError(err) end
            elseif (item.type == 1 and item.usable) or (item.type == 3 and item.ammo > 0) then
                if (match.readyAt[selected] or 0) > clock or (match.pending[selected] or 0) > clock then return end
                local ok, err = request("room_game", "quick_slot", selected)
                if ok then match.pending[selected] = clock + 1500; match.updateSlots()
                elseif err then MessageBox.ShowError(err) end
            end
        end
        local originalSizeChanged = gui.EventSizeChanged
        gui.EventSizeChanged = function(sender, event)
            match.layoutHud()
            if originalSizeChanged then originalSizeChanged(sender, event) end
        end
    end
    match.data = data
    match.updateHud(data)
end

function Match.restore(match)
    if state.EventLeave then
        local ok, err = pcall(state.EventLeave)
        if not ok then print(err) end
    end
    Gui.Clear(gui)
    local saved = match.saved
    state, phase, backdrop = saved.state, saved.phase, saved.backdrop
    game.CurrentState = state
    gui.Size, ComFuc.locationChanged = saved.viewport, saved.locationChanged
    gui.EventSizeChanged, gui.EventEscPressed, gui.EventConfirmClose = saved.sizeChanged, saved.esc, saved.confirm
    for _, child in ipairs(saved.children) do child.Parent = gui end
    request("battle_clear")
end

local function practiceRoomOptions(desc)
    return desc.room_name, desc.password or "", desc.level_id or 0, desc.game_type or "",
        desc.max_client_num or 0, desc.spawn_time or 0, tostring(desc.join_halfway == true),
        tostring(desc.check_balance == true), desc.can_be_watched or 0, desc.enter_limit or 0
end
local function showLobby(id)
    changeState("state_lobby", "Client.StateLobby")
    local levels, rooms, levelRevision = {}, {}, -1
    function state:GetCharacterId() return id end
    local matchMusic = false
    function state:PlaySpecialAudioForMatch(playing)
        if playing == matchMusic then return end
        matchMusic = playing
        game:PlayAudioMusic(playing and 4 or 0)
    end
    local currentRoom, slots, roomTimer, joining
    local roomChanged, optionReply, readyReply
    local match, enteringUntil, leavingUntil, matchError, nextPing
    local lobby = state
    local function fire(event, value)
        if lobby[event] then lobby[event](lobby, value or {}) end
    end
    function state:GetCharacterName() return SelectCharacter.role_text or "" end
    function state:GetSelfRoomInfo() return currentRoom end
    function state:GetSlot(index) return slots and slots[index] or {} end
    local function restoreMatch()
        Match.restoreOnDisconnect = nil
        if match then Match.restore(match) end
        match, enteringUntil, leavingUntil, nextPing = nil, nil, nil, nil
        MessageBox.CloseWaiter()
    end
    local function quitMatch()
        if leavingUntil then return end
        if match then match.acceptInput = false end
        request("battle_input", -1)
        local ok, err = request("room_game", "leave")
        leavingUntil = clock + (ok and 6000 or 0)
        if err then matchError = err end
    end
    local function failMatch(err)
        matchError = err
        quitMatch()
    end
    local function syncMatch(data)
        if match and match.motionError then failMatch(match.motionError); return end
        if not match then
            local errorText
            match, errorText = Match.open(data, quitMatch)
            Match.restoreOnDisconnect = restoreMatch
            if errorText then failMatch(errorText); return end
            -- Present the original loading screen for one frame before decoding the map.
            enteringUntil = clock + 25000
            return
        end
        if not match.info then
            local ok, err = pcall(Match.load, match)
            if not ok then failMatch(err); return end
        end
        if data.loadReady and not match.loaded then
            local ok, err = request("room_game", "loaded")
            if not ok then failMatch(err); return end
            match.loaded = true
        end
        if data.spawned then
            local previous = match.data
            local slot = match.weaponSlot
            local item = (data.equipment or {})[slot]
            if not item or item.type ~= 2 then slot, item = firstMatchWeapon(data) end
            local reposition = not match.updateHud or data.spawnRevision ~= previous.spawnRevision
                or data.x ~= previous.x or data.y ~= previous.y or data.z ~= previous.z or data.yaw ~= previous.yaw
            if reposition then match.clipRevisions, match.activeEffects = {}, {} end
            if reposition or slot ~= match.weaponSlot or (item and item.resource) ~= match.weaponResource
                or (item and item.ammo) ~= match.weaponCapacity or backDeviceKey(data) ~= match.deviceKey then
                local ok, err = pcall(Match.spawn, match, data, quitMatch, reposition, slot)
                if not ok then failMatch(err); return end
            end
            for refilledSlot, clip in pairs(data.reloadedClips or {}) do
                if match.clipRevisions[refilledSlot] ~= clip.revision then
                    request("battle_refill", refilledSlot, clip.ammo, tostring(clip.waitForCooldown == true))
                    match.clipRevisions[refilledSlot] = clip.revision
                end
            end
            if not match.acknowledged then
                local ok, err = request("room_game", "spawned")
                if not ok then failMatch(err); return end
                match.acknowledged, enteringUntil = true, nil
                MessageBox.CloseWaiter()
            end
            match.data = data
            match.acceptInput = match.acknowledged and not data.ended and (data.health or 0) > 0
            if match.acceptInput then
                local effects = data.effects or {}
                for id in pairs(match.activeEffects) do
                    if not effects[id] then
                        request("battle_effect", id, 0, 0)
                        match.activeEffects[id] = nil
                    end
                end
                for id, effect in pairs(effects) do
                    if match.activeEffects[id] ~= effect.revision then
                        request("battle_effect", id, effect.seconds, effect.speed)
                        match.activeEffects[id] = effect.revision
                    end
                end
            end
            local placed = data.placedSkills or {}
            for id in pairs(match.placedSkills) do
                if not placed[id] then match.placedSkills[id] = nil end
            end
            for id, device in pairs(placed) do
                if not match.placedSkills[id] then
                    local ok = request("battle_placed", id, device.kind, device.x, device.y, device.z, device.seconds)
                    if ok then match.placedSkills[id] = true end
                end
            end
            for actionSlot, revision in pairs(data.activations or {}) do
                if match.actionRevisions[actionSlot] ~= revision then
                    match.actionRevisions[actionSlot] = revision
                    match.pending[actionSlot] = nil
                    local quick = (data.equipment or {})[actionSlot]
                    if quick then
                        match.readyAt[actionSlot] = clock + math.max(0, quick.cooldown or 0) * 1000
                        if quick.type == 1 and (quick.subtype == 13 or quick.subtype == 14) and match.acceptInput then
                            request("battle_place", actionSlot, quick.range or 0)
                        end
                    end
                end
            end
            match.updateHud(data)
            if not nextPing or clock >= nextPing then
                nextPing = clock + 3000
                request("room_game", "ping")
            end
            if data.ended and not match.ending then
                match.ending = true
                dialog("对局已结束。", GetUTF8Text("button_common_OK"), quitMatch)
            end
        else
            match.data = data
        end
    end
    local function syncRoom(data, entered)
        for _, resource in ipairs(data.peerWeapons or {}) do
            local weapon = weaponDefinition(resource)
            if weapon then
                request("battle_remote_weapon", resource, weapon.animation, weapon.receiver or "",
                    weapon.muzzle or "", weapon.hand or "")
            end
        end
        if data.room then
            currentRoom, slots = data.room, data.slots
            roomChanged = true
        end
        local replies = data.replies or {}
        if replies.option ~= nil then optionReply = replies.option end
        if replies.ready ~= nil then readyReply = replies.ready end
        local enterFailed = replies.enterGame or (replies.start and replies.start ~= 0)
        if replies.leftGame or enterFailed then restoreMatch() end

        -- PDE room callbacks read game.CurrentState. Repaint only once the lobby is active.
        if state == lobby then
            if entered then fire("EventEnterRoomSuccess") end
            if roomChanged then
                roomChanged = nil
                fire("EventRoomClientListChanged")
            end
            if optionReply ~= nil then
                local ret = optionReply
                optionReply = nil
                fire(ret == 0 and "EventRoomOptionChanged" or "EventRoomOptionChangedFailed", {Ret = ret})
            end
            if readyReply ~= nil then
                local ret = readyReply
                readyReply = nil
                fire("EventGameReady", {Ret = ret})
            end
        end
        if replies.leftGame then
            if matchError then MessageBox.ShowError(matchError); matchError = nil end
        elseif enterFailed then
            MessageBox.ShowError("服务器拒绝进入对局，请确认房间状态后重试。")
        elseif not leavingUntil and (data.battle or match) then
            syncMatch(data.battle or match.data)
        end
    end
    local function leaveRoom(detail)
        restoreMatch()
        timerManager:RemoveTimer(roomTimer)
        roomTimer, currentRoom, slots = nil, nil, nil
        roomChanged, optionReply, readyReply = nil, nil, nil
        MessageBox.CloseWaiter()
        fire("EventLeaveChannel")
        if detail then MessageBox.ShowError(detail) end
        lobby:RequestRoomList()
    end
    local function join(command, ...)
        if joining or currentRoom then return end
        joining = true
        local args = {...}
        enqueue(function()
            joining = false
            if state ~= lobby then return end
            local data, err = request(command, unpack(args))
            if not data or not data.room then
                MessageBox.CloseWaiter()
                local ret = data and data.result
                local messages = {[1] = "房间已关闭或暂时不可进入。", [2] = "房间密码错误。", [3] = "房间已满。"}
                MessageBox.ShowError(err or (data and data.message) or messages[ret] or "无法进入练习赛房间。")
                return
            end
            syncRoom(data, true)
            roomTimer = timerManager:AddTimer(0.25)
            roomTimer.EventOnTimer = function()
                local update, detail = request("room_poll")
                if not update then
                    request("room_leave")
                    leaveRoom(matchError or detail)
                    matchError = nil
                    return
                end
                syncRoom(update, false)
                if leavingUntil and clock >= leavingUntil then
                    request("room_leave")
                    leaveRoom(matchError or "对局频道没有确认退出，已返回练习赛列表。")
                    matchError = nil
                elseif enteringUntil and clock >= enteringUntil then
                    enteringUntil = nil
                    if match then failMatch("等待对局出生超时。")
                    else MessageBox.CloseWaiter(); MessageBox.ShowError("等待开局超时，请重试。") end
                end
            end
        end)
    end
    function state:CreateRoom(desc) join("room_create", practiceRoomOptions(desc)) end
    function state:EnterRoom(uid, password) join("room_enter", uid, password or "") end
    function state:LeaveRoom()
        enqueue(function()
            if state ~= lobby or not currentRoom then return end
            local _, err = request("room_leave")
            leaveRoom(err)
        end)
    end
    local function roomCommand(command, ...)
        local ok, err = request(command, ...)
        if not ok then MessageBox.CloseWaiter(); MessageBox.ShowError(err) end
    end
    function state:RoomChangeOption(desc) roomCommand("room_option", practiceRoomOptions(desc)) end
    function state:Ready(ready) roomCommand("room_ready", tostring(ready)) end
    function state:ChangeSlot(index) roomCommand("room_slot", index) end
    -- This server implements the room state but has no room chat, invite or kick requests.
    function state:Chat() MessageBox.ShowError("当前服务器尚未接入房间聊天。") end
    function state:RoomInvite() MessageBox.ShowError("当前服务器尚未接入房间邀请。") end
    function state:RoomKickClient() MessageBox.ShowError("当前服务器尚未接入房间踢人。") end
    local function enterBattle(action)
        if enteringUntil or match then return end
        local ok, err = request("room_game", action)
        if ok then enteringUntil = clock + 25000
        else MessageBox.CloseWaiter(); MessageBox.ShowError(err) end
    end
    function state:StartGame() enterBattle("start") end
    function state:EnterGame() enterBattle("enter") end
    function state:GetLevelCount() return #levels end
    function state:GetLevelInfo(index) return levels[index + 1] end
    function state:GetRoomCount() return #rooms end
    function state:GetRoomInfo(index) return rooms[index + 1] end
    function state:GetRoomListCompareFunc() return roomListLess end
    function state:RequestRoomList()
        local lobby = self
        enqueue(function()
            if state ~= lobby then return end
            local data, err = request("room_list")
            if not data then
                MessageBox.CloseWaiter()
                MessageBox.ShowError(err or "无法刷新房间列表。")
                return
            end
            if levelRevision ~= data.levelRevision then
                levels, levelRevision = data.levels, data.levelRevision
                if lobby.EventUpdateLevelList then lobby.EventUpdateLevelList(lobby, {}) end
            end
            rooms = data.rooms
            if lobby.EventRoomListChanged then lobby.EventRoomListChanged(lobby, {}) end
        end)
    end
    -- The current lobby session has no matchmaking team. The PDE expects an
    -- empty slot object and a list-changed event, including in solo mode.
    function state:GetTeamSlot() return {} end
    function state:RequestTeamMemberList()
        local lobby = self
        enqueue(function()
            if state == lobby and lobby.EventTeamMemberListChanged then
                lobby.EventTeamMemberListChanged(lobby, {})
            end
        end)
    end
    function state:MatchingGame()
        MessageBox.ShowError("当前安卓客户端尚未接入快速匹配。")
        return false
    end
    function state:EnterAvatarRoom()
        changeState("state_avatar", "Client.StateAvatar")
        function state:GetCharacterId() return id end
        function state:ReturnToLobby() showLobby(id) end
        backdrop = "/ui/skinF/" .. SelectCharacter.bgRes[SelectCharacter.role_job_id + 1] .. ".dds"
        require("state_avatar.lua")
    end
    require("state_lobby.lua")
    -- Bind the in-lobby UI to the existing session on either entry path.
    if state.EventInitUI then state.EventInitUI() end
end
local function showCharacterSelect()
    changeState("state_select_character", "Client.StateSelectCharacter")
    function state:EnterLobby(id)
        enqueue(function()
            local ok, err = request("enter_lobby", id)
            if not ok then MessageBox.CloseWaiter(); MessageBox.ShowError(err); return end
            showLobby(id)
            MessageBox.CloseWaiter()
        end)
    end
    require("state_select_character.lua")
end
local rememberLogin
local function showLogin()
    changeState("login", "Client.StateLogin")
    function state:Login(account)
        local field = gui:FindChild("password")
        local password = field and field.Text or ""
        local remember = rememberLogin and rememberLogin.Check == true
        enqueue(function()
            local ok, err = request("login", account or "", password, tostring(remember))
            if not ok then MessageBox.ShowError(err); return end
            if field then field.Text = "" end
            Login.Hide()
            showCharacterSelect()
        end)
    end
    Login.Show()
    local root = gui:FindChild("login_root")
    if not rememberLogin then
        rememberLogin = Gui.CheckBox "remember_login" {
            Location = vector(473, 724), Size = vector(256, 24),
            FontSize = 16, Text = "记住账号和密码",
            EventCheckChanged = function(self)
                if not self.Check then request("login_forget") end
            end,
        }(root, nil)
    end
    local saved = request("login_saved")
    rememberLogin.Check = saved and saved.account and saved.account ~= "" or false
    if rememberLogin.Check then
        root:FindChild("player").Text = saved.account
        root:FindChild("password").Text = saved.password
    else
        root:FindChild("password").Text = ""
    end
end
function game:LogoutCharacter()
    if phase ~= "state_lobby" and phase ~= "state_avatar" then return end
    local origin = state
    enqueue(function()
        if state ~= origin then return end
        local ok, err = request("logout_character")
        MessageBox.CloseWaiter()
        if not ok then
            if origin.GetSelfRoomInfo and origin:GetSelfRoomInfo() then origin:LeaveRoom() end
            MessageBox.ShowError(err)
            return
        end
        showCharacterSelect()
    end)
end
function game:LogoutAccount()
    enqueue(function() request("logout"); showLogin() end)
end

local function resetDisconnectedUi()
    pending = {}
    for id in pairs(dialogCallbacks) do request("close_dialog", id) end
    dialogCallbacks = {}
    MessageBox.CloseWaiter()
    if Match.restoreOnDisconnect then Match.restoreOnDisconnect() end
end

local function field(value)
    return (tostring(value or ""):gsub("\\", "\\\\"):gsub("\t", "\\t"):gsub("\r", "\\r"):gsub("\n", "\\n"))
end
local function buyPart(box, name, kind, x, y, width, height)
    box.Parts = box.Parts or {}
    local part = box.Parts[name]
    if not part then
        part = newWidget(kind, "shop_" .. name)
        part.FontSize = 16
        part.TextColor = XRGB(70, 38, 24)
        part.Parent = box
        box.Parts[name] = part
    end
    part.Location, part.Size = vector(x, y), vector(width, height)
    return part
end
local function layoutBuyBox(box)
    local w, h = box.Size.x, box.Size.y
    local product = box.State ~= "kBSLoading" and box.State ~= "kBSEmpty" and box.Name ~= nil
    local shop = product and box.State == "kBSShop"
    local skin = box.Skin or {}
    local card = box.Type == "kBTCard"
    local iconSize = card and 84 or 72
    local iconX, iconY = card and 12 or 9, 39
    local iconFrame = buyPart(box, "item_frame", "Picture", iconX, iconY, iconSize, iconSize)
    iconFrame.Visible = product and box.GradeImage ~= nil
    iconFrame.Image = box.GradeImage
    local icon = buyPart(box, "item_icon", "Button", iconX + 3, iconY + 3, iconSize - 6, iconSize - 6)
    icon.Visible, icon.Image = product and box.Icon ~= nil, box.Icon
    icon.EventClick = nil
    if shop and box.EventIconClick then icon.EventClick = function() box.EventIconClick(box, {}) end end
    local lock = buyPart(box, "item_lock", "Picture", iconX, iconY, iconSize, iconSize)
    lock.Visible, lock.Image = shop and box.NA and skin.NAImage ~= nil, skin.NAImage
    local title = buyPart(box, "item_name", "Label", 55, 2, w - 110, 26)
    title.Visible, title.Text = product, box.Name
    title.TextColor, title.TextAlign = XRGB(255, 255, 255), "kAlignCenterMiddle"
    local infoX = iconX + iconSize + 18
    local detail = buyPart(box, "item_details", "Label", infoX, 42, w - infoX - 95, 21)
    detail.Visible, detail.Text = shop and box.Count ~= nil, box.Count
    local value = buyPart(box, "item_price", "Label", infoX, 65, w - infoX - 95, 25)
    value.Visible = product
    value.Text = shop and ((tonumber(box.Discounting) or 0) > 0 and box.NewPrice or box.Price)
        or (box.Prices or {})[(box.PriceIndex or 0) + 1]
    value.TextColor = shop and (tonumber(box.Discounting) or 0) > 0 and box.NewPriceTextColor or XRGB(70, 38, 24)
    value.Image = not shop and skin.PriceBgImage or nil
    value.TextPadding = vector(not shop and 6 or 0, 0, 0, 0)
    local money = buyPart(box, "price_currency", "Picture", w - (card and 104 or 133), 67, 24, 24)
    money.Visible, money.Image = shop and box.CurrencyIcon ~= nil, box.CurrencyIcon
    local flags = buyPart(box, "feature", "Picture", 0, 0, 66, 72)
    flags.Visible, flags.Image = shop and box.FeatureImage ~= nil, box.FeatureImage
    local priceChoices = shop and (box.Currencies or {}) or {}
    for i = 1, 4 do
        local choice = priceChoices[i]
        local currency = buyPart(box, "currency_" .. i, "Picture", w - 10 - i * 18, 5, 18, 18)
        currency.Visible, currency.Image = choice ~= nil, choice and choice.Icon
    end
    local function button(name, label, style, x, y, width, action, visible)
        local btn = buyPart(box, name, "Button", x, y, width, 24)
        btn.Visible = visible and action ~= nil
        btn.Style, btn.Text = style, GetUTF8Text(label)
        btn.TextColor = XRGB(255, 255, 255)
        btn.ClickAudio = "button"
        btn.EventClick = action and function() action(box, {}) end or nil
    end
    if card then
        local width = math.floor((w - 32) / 3)
        button("buy", "button_common_Buy", "ButtonShopBuy", 10, h - 31, width, box.EventBuyClick, shop)
        button("cart", "button_common_Shopping_Card", "ButtonShopCart", 16 + width, h - 31, width, box.EventCartClick, shop)
        button("give", "button_common_Gift", "ButtonShopGive", 22 + 2 * width, h - 31, width, box.EventGiveClick, shop and box.CanGive)
    else
        button("buy", "button_common_Buy", "ButtonShopBuy", w - 96, h - 60, 84, box.EventBuyClick, shop)
        button("cart", "button_common_Shopping_Card", "ButtonShopCart", w - 96, h - 31, 84, box.EventCartClick, shop)
        button("give", "button_common_Gift", "ButtonShopGive", w - 189, h - 31, 84, box.EventGiveClick, shop and box.CanGive)
    end
    button("remove", "button_common_Cancel", "ButtonShopCart", w - 96, h - 31, 84,
        box.EventCancelClick, product and not shop and box.CanCancel ~= false)
    box.CmbPrice.Visible = false
    if product and not shop and #(box.Prices or {}) > 1 then
        value.EventClick = function()
            box.PriceIndex = ((box.PriceIndex or 0) + 1) % #box.Prices
            if box.EventPriceChanged then box.EventPriceChanged(box, {}) end
        end
    else
        value.EventClick = nil
    end
end
local function layoutBuyFlow(flow)
    local columns, cardWidth, cardHeight, count = 2, 365, 130, 0
    local first
    for _, child in ipairs(flow.children) do
        if child.kind == "BuyBox" then first = child; break end
    end
    if not first then
        if flow.Size.x <= 0 then return end
        local useMargins = false
        for _, child in ipairs(flow.children) do
            if child.Visible and child.CanMove == true then useMargins = true; break end
        end
        if useMargins then
            local x, y, height = 0, 0, 0
            local gap = flow.ControlSpace or 0
            for _, child in ipairs(flow.children) do
                if child.Visible and child.CanMove == true then
                    local margin = child.Margin or vector()
                    local width = margin.x + child.Size.x + margin.z
                    if x > 0 and x + width > flow.Size.x then x, y, height = 0, y + height + gap, 0 end
                    child.Location = vector(x + margin.x, y + margin.y)
                    x = x + width + gap
                    height = math.max(height, margin.y + child.Size.y + margin.w)
                end
            end
            return
        end
        if flow.ControlAlign ~= "kAlignMiddle" then return end
        local row, x, y, height = {}, 0, 0, 0
        local function placeRow()
            local left = 0
            for _, child in ipairs(row) do
                child.Location = vector(left, y + (height - child.Size.y) / 2)
                left = left + child.Size.x
            end
            y, row, x, height = y + height, {}, 0, 0
        end
        for _, child in ipairs(flow.children) do
            if child.Visible then
                if x > 0 and x + child.Size.x > flow.Size.x then placeRow() end
                row[#row + 1] = child
                x, height = x + child.Size.x, math.max(height, child.Size.y)
            end
        end
        placeRow()
        return
    end
    if not first.State then return end
    if first.Type == "kBTCard" then columns, cardWidth, cardHeight = 3, 248, 228 end
    local gap = flow.ControlSpace or 6
    local available = flow.Size.x
    if available == 0 then return end
    cardWidth = math.min(cardWidth, math.floor((available - (columns - 1) * gap) / columns))
    local x = math.floor((available - columns * cardWidth - (columns - 1) * gap) / 2)
    for _, child in ipairs(flow.children) do
        if child.kind == "BuyBox" then
            child.Size = vector(cardWidth, cardHeight)
            child.Location = vector(x + (count % columns) * (cardWidth + gap), 5 + math.floor(count / columns) * (cardHeight + 4))
            count = count + 1
        elseif child.kind == "NewPagesBar" then
            child.Location = vector(math.floor((available - child.Size.x) / 2), flow.Size.y - child.Size.y)
        end
    end
end
local function layoutPagesBar(bar)
    local count = math.max(1, bar.PageCount or 1)
    local index = math.max(1, math.min(count, bar.CurrIndex or 1))
    local pageButtons = math.min(count, 5)
    local first = math.max(1, math.min(index - 2, count - pageButtons + 1))
    local step = math.min(38, math.floor(bar.Size.x / (pageButtons + 2)))
    local side = math.min(bar.Size.y, step - 4, 32)
    local x = math.floor((bar.Size.x - (pageButtons + 1) * step - side) / 2)
    local y = math.floor((bar.Size.y - side) / 2)
    local function pageButton(name, xPos)
        local button = buyPart(bar, name, "Button", xPos, y, side, side)
        if not bar.Parent or bar.Parent.kind ~= "FlowLayout" then button.name = bar.name .. "_" .. name end
        return button
    end
    local function selectPage(page)
        if page < 1 or page > count or page == index then return end
        bar.CurrIndex = page
        if bar.EventIndexChanged then bar.EventIndexChanged(bar, {}) end
    end
    for i = 1, 5 do
        local button = pageButton("page_" .. i, x + step * i)
        local page = first + i - 1
        button.Visible = i <= pageButtons
        button.Text, button.Style = tostring(page), "NewPagesBar.IndexBtn"
        button.TextColor = XRGB(255, 255, 255)
        button.PushDown = page == index
        button.EventClick = function() selectPage(page) end
    end
    for _, direction in ipairs({-1, 1}) do
        local left = direction < 0
        local button = pageButton(left and "previous" or "next", left and x or x + step * (pageButtons + 1))
        button.Style = left and "NewPagesBar.LeftBtn" or "NewPagesBar.RightBtn"
        button.Enable = index + direction >= 1 and index + direction <= count
        button.EventClick = function() selectPage(index + direction) end
    end
end
local function controlSkin(widget, skin, enabled)
    if not skin then return end
    local function picture(name, image, location, size)
        local part = widget[name]
        if not part then
            part = newWidget("Picture")
            widget[name], part.Parent = part, widget
        end
        part.Image, part.Location, part.Size = image, location, size
        part.Visible = image ~= nil
    end
    if widget.kind == "CheckBox" then
        local image
        if widget.Check then image = not enabled and skin.OnDisabledImage or skin.OnImage
        else image = not enabled and skin.OffDisabledImage or skin.OffImage end
        local side = math.min(22, widget.Size.y)
        picture("CheckMark", image, vector(0, (widget.Size.y - side) / 2), vector(side, side))
        widget.TextPadding = vector(side + 4, 0, 0, 0)
    elseif widget.kind == "ComboBox" then
        local width = math.min(widget.Size.x, widget.Size.y)
        local text = enabled and skin.TextNormalImage or skin.TextDisabledImage
        local arrow = enabled and skin.ButtonNormalImage or skin.ButtonDisabledImage
        widget.ComboTextBackground = text
        picture("ComboArrow", arrow, vector(widget.Size.x - width, 0), vector(width, widget.Size.y))
        widget.TextPadding = vector(8, 0, width, 0)
    elseif widget.kind == "Slider" then
        local size = widget.ThumbSize or vector(22, 22)
        local min, max = widget.MinValue or 0, widget.MaxValue or 100
        local frac = math.max(0, math.min(1, ((widget.CurValue or min) - min) / math.max(max - min, 0.0001)))
        local image = not enabled and skin.ThumbDisabledImage
            or widget.IsCapture and skin.ThumbDownImage or skin.ThumbNormalImage
        local trackHeight = math.min(8, widget.Size.y)
        picture("SliderTrack", skin.BackgroundImage, vector(0, (widget.Size.y - trackHeight) / 2), vector(widget.Size.x, trackHeight))
        picture("SliderThumb", image, vector(frac * math.max(0, widget.Size.x - size.x), (widget.Size.y - size.y) / 2), size)
    end
end
local function layoutTreeList(list)
    if not list.TreeHeader then
        list.TreeHeader = newWidget("Control", list.name .. "_headers")
        list.TreeHeader.Parent = list
        list.TreeHeaderCells, list.TreeRows = {}, {}
    end
    local headerHeight = list.HeaderHeight or 29
    local itemHeight, itemGap = list.ItemHeight or 41, list.ItemGap or 0
    local width, headers = list.Size.x, list.Columns
    local headerSkin = list.HeaderSkin or {}
    local itemSkin = list.ItemSkin or {}
    local x = 0
    for index, columnInfo in ipairs(headers) do
        local col = index - 1
        local caption = list.TreeHeaderCells[index]
        if not caption then
            caption = newWidget("Label", list.name .. "_header_" .. col)
            caption.Parent = list.TreeHeader
            list.TreeHeaderCells[index] = caption
        end
        local cellWidth = math.max(0, math.min(width - x, columnInfo.Width))
        caption.Location, caption.Size = vector(x, 0), vector(cellWidth, headerHeight)
        caption.Visible, caption.Image = cellWidth > 0, headerSkin.NormalImage
        caption.Text, caption.TextAlign = columnInfo.Text, "kAlignCenterMiddle"
        caption.FontSize, caption.TextColor = headers.FontSize or list.FontSize, headers.TextColor
        caption.ClickAudio = list.HeaderClickAudio
        if headers.Clickable and headers.EventItemClick then
            caption.EventClick = function()
                local previous = list.TreeSort
                headers.EventItemClick(headers, {Column = col})
                if previous and previous.column == col and list.TreeSort then
                    list.TreeSort.reverse = not previous.reverse
                    sortTreeList(list)
                end
            end
        else
            caption.EventClick = nil
        end
        x = x + cellWidth
    end
    for index = #headers + 1, #list.TreeHeaderCells do list.TreeHeaderCells[index].Visible = false end
    local capacity = math.max(0, math.floor((list.Size.y - headerHeight + itemGap) / (itemHeight + itemGap)))
    local items = list.RootItem.Children
    local shown = math.min(capacity, list.DrawItemBgWhenEmpty and capacity or #items)
    for index = 1, shown do
        local row = list.TreeRows[index]
        if not row then
            row = newWidget("Control", list.name .. "_row_" .. index)
            row.Parent = list
            row.RowCells = {}
            row.EventClick = function()
                local item = row.TreeItem
                if not item or item.CanSelect == false then return end
                list.SelectedItem = item
                if list.EventClick then list.EventClick(list, {}) end
            end
            row.EventDoubleClick = function()
                if row.TreeItem and row.TreeItem.CanSelect ~= false and list.EventDoubleClick then
                    list.SelectedItem = row.TreeItem
                    list.EventDoubleClick(list, {})
                end
            end
            list.TreeRows[index] = row
        end
        local item = items[index]
        local selected = item and list.SelectedItem == item
        row.TreeItem, row.Visible, row.Enable = item, true, item ~= nil
        row.Location, row.Size = vector(0, headerHeight + (index - 1) * (itemHeight + itemGap)), vector(x, itemHeight)
        row.Image = selected and itemSkin.SelectedImage or itemSkin.BackgroundImage
        row.ClickAudio = list.ItemClickAudio
        local left = 0
        for cellIndex, columnInfo in ipairs(headers) do
            local col = cellIndex - 1
            local cell = row.RowCells[cellIndex]
            if not cell then
                cell = newWidget("Label", row.name .. "_col_" .. col)
                cell.Parent = row
                row.RowCells[cellIndex] = cell
            end
            local cellWidth = math.max(0, math.min(width - left, columnInfo.Width))
            cell.Visible = item ~= nil and cellWidth > 0
            cell.Location, cell.Size = vector(left, 0), vector(cellWidth, itemHeight)
            cell.Text, cell.TextAlign = item and item:GetText(col) or "", columnInfo.TextAlign
            cell.FontSize = list.FontSize or 16
            cell.TextPadding = vector(4, 0, 4, 0)
            cell.TextColor = item and ((selected and item.HighlightColors[col]) or item.Colors[col]) or list.TextColor
            local icon = item and item.Icons[col]
            if icon and not cell.TreeIcon then
                cell.TreeIcon = newWidget("Control")
                cell.TreeIcon.Parent = cell
            end
            if cell.TreeIcon then
                local size = math.min(32, itemHeight - 4, cellWidth)
                cell.TreeIcon.Location, cell.TreeIcon.Size = vector((cellWidth - size) / 2, (itemHeight - size) / 2), vector(size, size)
                cell.TreeIcon.Image, cell.TreeIcon.Visible = icon, icon ~= nil
            end
            left = left + cellWidth
        end
        for cellIndex = #headers + 1, #row.RowCells do row.RowCells[cellIndex].Visible = false end
    end
    for index = shown + 1, #list.TreeRows do list.TreeRows[index].Visible = false end
end

local function appearance(parts)
    if not parts then return "" end
    local slots = {}
    for part = 0, 17 do slots[#slots + 1] = (parts[part] or ""):gsub("%z", "") end
    return table.concat(slots, "\0")
end
local function exportWidget(lines, widget, parentX, parentY, parentEnabled)
    if not widget.Visible then return end
    if widget.kind == "FlowLayout" then layoutBuyFlow(widget) end
    if widget.kind == "BuyBox" then layoutBuyBox(widget) end
    if widget.kind == "ListTreeView" and (widget.RenderTreeList
        or (widget.name == "left_list" or widget.name == "right_list") and LobbyPlayGame and LobbyPlayGame.ui
        and LobbyPlayGame.ui[widget.name] == widget) then layoutTreeList(widget) end
    if widget.kind == "NewPagesBar" and widget.Size.x > 76 then
        layoutPagesBar(widget)
    end
    local size, location = layoutMetrics(widget)
    local parent = widget.Parent
    -- The reward script sets each row's width to its actual number of items.
    -- Omit placeholders outside that width before its fade colors are applied.
    if parent and parent.Parent and parent.Parent.name == "main_sson"
        and (parent.name == "goods_content1" or parent.name == "goods_content2")
        and location.x + size.x > parent.Size.x then return end
    local x, y = parentX + location.x, parentY + location.y
    local enabled = parentEnabled and widget.Enable
    local skin = widget.Skin
    if type(skin) == "string" then skin = skins[skin] end
    -- Unresolved native skin handles have no Android image data.
    if type(skin) ~= "table" then skin = nil end
    controlSkin(widget, skin, enabled)
    local overlay = skin and ((not enabled and (skin.DisabledImage or skin.DisableImage))
        or (widget.PushDown and (skin.DownImage or skin.PushDownImage or skin.PushedImage)))
    local foreground = widget.ForeGroundImage or widget.ForegroundImage or widget.Image
    local background = overlay or widget.ComboTextBackground or foreground or (skin and (skin.BackgroundImage or skin.CtrlImage)) or {}
    if type(background) ~= "table" or widget.kind == "Slider" then background = {} end
    local color = widget.BackgroundColor
    if overlay or foreground or color == nil then color = 4294967295 end
    if not background.path and (skin or widget.BackgroundColor == nil) then color = 0 end
    local slicing = background.border or vector()
    local padding = widget.TextPadding or widget.Padding or vector()
    local align = widget.TextAlign
    if not align then align = widget.kind:match("Btn$") or widget.kind == "Button" and "kAlignCenterMiddle" or "kAlignLeftMiddle" end
    if align == "Btn" then align = "kAlignCenterMiddle" end
    local font = widget.TextureFont
    local glyphs = {}
    if font and font.glyphs then
        for code, glyph in pairs(font.glyphs) do glyphs[#glyphs + 1] = code .. "," .. table.concat(glyph, ",") end
    end
    if widget.kind == "ColorPicker" or widget.kind == "ColorSwatch" then color = widget.BackgroundColor end
    if widget.kind == "ColorPicker" and widget.Parent and widget.Parent.Skin then
        local pickerSkin = widget.Parent.Skin
        background = pickerSkin.ColorBackgroundImage1 or background
        slicing = background.border
    end
    local shopPreview = widget.kind == "CharacterAnimCard" and widget.ID == 1 and size.x == 279 and size.y == 454
    if shopPreview then
        background = Gui.Image("ui/skinF/skin_common_background20.tga", vector(0, 0, 0, 0))
        color, slicing = XRGB(255, 255, 255), background.border
    end
    local preview = (phase == "state_avatar" and widget.name == "avatar_mid" and "workshop") or (shopPreview and "shop") or (widget.kind == "HeadPhotoCard" and widget.ID == 0 and "head")
        or (widget.kind == "CharacterAnimCard" and ((not widget.ID or widget.ID == 0 or widget.ID == 1) and "full"
            or widget.ID == 3 and "other" or widget.ID == 8 and "rank")) or ""
    local staticCard
    if widget.kind == "CharacterStaticCard" then
        local cards = widget.For_Lobby == false and workshopCards or staticCards
        local info = cards[widget.ID]
        if info and next(info.parts) then staticCard = info end
    end
    local pointer = (widget.EventMouseDown and 1 or 0) + (widget.EventMouseUp and 2 or 0)
        + (widget.EventMouseMove and 4 or 0) + (widget.EventRightClick and 8 or 0)
        + (widget.EventDoubleClick and 16 or 0)
    local kind = parent == gui and widget.name == "coverControl2" and "ModalControl" or widget.kind
    local pictureInBrowser = widget.kind == "Picture" and parent and parent.kind == "ImageBrowser"
    lines[#lines + 1] = table.concat({
        kind, field(widget.name), x, y, size.x, size.y,
        packedColor(color), field(background.path), slicing.x, slicing.y, slicing.z, slicing.w,
        field(not pictureInBrowser and widget.Text or nil), widget.FontSize or 16, packedColor(widget.TextColor or 4294967295),
        field(align), widget.TextPassword and 1 or 0, widget.MaxLength or 50,
        widget.id, enabled and 1 or 0, widget.EventClick and 1 or 0,
        widget.EventValueEnter and 1 or 0, padding.x, padding.y, padding.z, padding.w,
        widget.AutoWrap and 1 or 0, field(font and font.path), table.concat(glyphs, ";"), preview, pointer,
        field(type(widget.Icon) == "table" and widget.Icon.path or nil), widget.IconTextSpace or 0,
        staticCard and (tonumber(staticCard.position) or 0) or "", field(staticCard and appearance(staticCard.parts))
    }, "\t")
    if widget.kind == "TabControl" then
        local tabSkin = widget.Skin
        if type(tabSkin) == "string" then tabSkin = skins[tabSkin] end
        if type(tabSkin) ~= "table" then tabSkin = nil end
        for i, item in ipairs(widget.Items or {}) do
            if item.Tab then
                local selected = i - 1 == widget.SelectedIndex
                item.Tab.Image = tabSkin and ((selected and tabSkin.DownImage) or tabSkin.NormalImage)
                local tint = selected and widget.HighlightTextColor or widget.TextColor
                if getmetatable(tint) == colorMeta and tint.a == 0 then tint = XRGB(tint.r, tint.g, tint.b) end
                item.Tab.TextColor = tint
            end
        end
    end
    for _, child in ipairs(widget.children) do
        if child == widget.RootPanel then constructors.Align(child, 0.5, 0.5) end
        exportWidget(lines, child, x, y, enabled)
    end
end
local function exportMenu(lines)
    if not activeMenu or not activeMenu.Opened then return end
    local menu = activeMenu
    local rows = menu.Items or {}
    if #rows == 0 then return end
    if not menu.TouchPanel then menu.TouchPanel = newWidget("ModalControl", "popup_menu_backdrop") end
    local panel = menu.TouchPanel
    -- Like the desktop popup, the backdrop captures a tap outside the menu to close it.
    if not panel.EventClick then panel.EventClick = function() menu:Close() end end
    panel.RootPanel.Visible = false
    panel.Size = gui.Size
    local width, height = math.max(150, menu.Size.x), 29
    local x = math.max(0, math.min(menu.Location.x, gui.Size.x - width))
    local y = math.max(0, math.min(menu.Location.y, gui.Size.y - height * #rows))
    menu.TouchRows = menu.TouchRows or {}
    for index, item in ipairs(rows) do
        local button = menu.TouchRows[index]
        if not button then
            button = newWidget("Button", "popup_menu_item_" .. index)
            menu.TouchRows[index] = button
            button.Parent = panel
            button.EventClick = function()
                menu.SelectedIndex = index - 1
                menu:Close()
                if menu.EventClick then menu.EventClick(menu, {Index = index - 1}) end
            end
        end
        button.Visible = item.Value ~= nil
        button.Enable = item.Enable
        button.Text = item.Value
        button.FontSize = 17
        button.Size, button.Location = vector(width, height), vector(x, y + (index - 1) * height)
        button.BackgroundColor = ARGB(255, 56, 37, 28)
        button.TextColor = item.Enable and XRGB(255, 238, 209) or XRGB(146, 126, 108)
    end
    for index = #rows + 1, #menu.TouchRows do menu.TouchRows[index].Visible = false end
    exportWidget(lines, panel, -gui.Size.x / 2, -gui.Size.y / 2, true)
end
local function frame()
    local preview = (phase == "state_avatar" or lg.resource == 0 or lg.resource == 1 or lg.resource == 6 or lg.resource == 7 or lg.resource == 3) and lg.previewParts
    local weapon = lg.showWeapon ~= false and lg.weapon or nil
    local rankWeapon = lg.rankWeapon
    local lines = { table.concat({gui.Size.x, gui.Size.y, field(backdrop), phase,
        next(timers) and 1 or 0, field(appearance(preview)), field(lg.animation), lg.rotation or 0,
        field(lg.resource == 3 and appearance(lg.otherPreviewParts) or ""),
        field(weapon and weapon.animation), field(weapon and weapon.receiver), field(weapon and weapon.muzzle),
        field(weapon and weapon.hand), lg.weaponRevision or 0,
        field(appearance(lg.rankParts)), field(rankWeapon and rankWeapon.animation), field(rankWeapon and rankWeapon.receiver),
        field(rankWeapon and rankWeapon.muzzle), field(rankWeapon and rankWeapon.hand), lg.rankWeaponRevision or 0,
        field(phase ~= "state_avatar" and trinketDevice(lg.trinkets)), field(trinketDevice(lg.otherTrinkets)),
        field(trinketDevice(lg.rankTrinkets))}, "\t") }
    local originX, originY = -gui.Size.x / 2, -gui.Size.y / 2
    for _, widget in ipairs(gui.children) do
        if widget.kind ~= "ModalControl" then exportWidget(lines, widget, originX, originY, true) end
    end
    for _, widget in ipairs(gui.children) do
        if widget.kind == "ModalControl" then exportWidget(lines, widget, originX, originY, true) end
    end
    exportMenu(lines)
    return table.concat(lines, "\n")
end
local function isActive(widget)
    if not widget or not widget.Visible or not widget.Enable then return false end
    if widget == gui or (activeMenu and activeMenu.Opened and widget == activeMenu.TouchPanel) then return true end
    return isActive(widget.Parent)
end
local function pointerEvent(widget, text)
    local x, y = (text or ""):match("^([^,]+),([^,]+)$")
    widget.CurrentCursorPosition = vector(tonumber(x), tonumber(y))
    return {CursorScreenPosition = widget.CurrentCursorPosition}
end
function android_step(operation, id, text)
    if operation == "network_login" then
        resetDisconnectedUi()
        showLogin()
        MessageBox.ShowError("暂时无法恢复游戏连接，请检查网络后重新登录。若刚才提交了操作，请先确认结果。")
    elseif operation == "network_lobby" or operation == "network_room_lost" then
        resetDisconnectedUi()
        showLobby(tonumber(text))
        if operation == "network_room_lost" then
            MessageBox.ShowError("房间连接已断开，已返回大厅。")
        elseif id == 1 then
            MessageBox.ShowError("游戏连接已恢复，已返回大厅。请确认刚才的操作结果后再试。")
        end
    elseif operation == "viewport" then
        local width, height = (text or ""):match("^(%d+),(%d+)$")
        width, height = tonumber(width), tonumber(height)
        if width and height and width > 0 and height > 0 then
            local scale = math.min(width / 1200, height / 900)
            matchViewport = vector(width / scale, height / scale)
            if phase == "state_game_main" then
                gui.Size = matchViewport
                ComFuc.locationChanged = (gui.Size.x - 1200) / 2
                for _, child in ipairs(gui.children) do
                    if child.kind == "ModalControl" then child.Size = gui.Size end
                end
                if gui.EventSizeChanged then gui.EventSizeChanged(gui, {}) end
            end
        end
    elseif operation == "battle_input" or operation == "battle_input_update" then
        if phase == "state_game_main" and state.EventAndroidInput then state.EventAndroidInput(id, tonumber(text)) end
        if operation == "battle_input_update" then return "" end
    elseif operation == "timer" then
        local now = tonumber(text)
        if not now and id > 0 and phase == "state_game_main" then
            local time, point = (text or ""):match("^(%d+)|(.+)$")
            now = tonumber(time)
            local camera = widgets[id]
            if point and isActive(camera) and camera.name == "battle_camera_touch" then
                camera:EventMouseMove(pointerEvent(camera, point))
            end
        end
        now = now or clock
        if lg.rotationSpeed and lg.rotationSpeed ~= 0 then
            lg.rotation = ((lg.rotation or 0) + lg.rotationSpeed * math.max(0, math.min(60, now - clock))) % 360
        end
        advanceTimers(now)
        if phase == "state_game_main" and state.EventAndroidMovement then state.EventAndroidMovement(now) end
    elseif operation == "back" then
        if activeMenu and activeMenu.Opened then activeMenu:Close()
        else
            local modal
            for i = #gui.children, 1, -1 do
                local child = gui.children[i]
                if child.kind == "ModalControl" and child.Visible then modal = child; break end
            end
            if modal then
                if modal.AllowEscToExit and modal.EventEscPressed then modal.EventEscPressed(modal, {}) end
            elseif gui.EventEscPressed then gui.EventEscPressed(gui, {}) end
        end
    elseif operation == "dialog" then
        local callback = dialogCallbacks[id]
        dialogCallbacks[id] = nil
        if callback and callback[tonumber(text)] then callback[tonumber(text)]() end
    else
        local widget = widgets[id]
        if operation == "pointer_cancel" and widget then
            widget.IsCapture = false
            if widget.kind == "RotateBtn" then lg:SetVanRotateSpeed(0) end
        elseif isActive(widget) then
            if operation == "input" and widget.kind == "Textbox" then
                widget.Text = text
                if widget.EventTextChanged then widget.EventTextChanged(widget, {}) end
            elseif operation == "enter" and widget.EventValueEnter then
                widget.EventValueEnter(widget, {})
            elseif operation:sub(1, 8) == "pointer_" then
                local event = pointerEvent(widget, text)
                if operation == "pointer_down" and widget.EventMouseDown then
                    if widget.ClickAudio and not widget.EventClick then clickAudio(widget) end
                    widget.EventMouseDown(widget, event)
                end
                if operation == "pointer_move" and widget.EventMouseMove then widget.EventMouseMove(widget, event) end
                local needsCapture = widget.EventMouseMove and widget.EventMouseDown
                if operation == "pointer_up" and widget.EventMouseUp and (not needsCapture or widget.IsCapture) then
                    widget.EventMouseUp(widget, event)
                end
                if operation == "pointer_right" and widget.EventRightClick then widget.EventRightClick(widget, event) end
                if operation == "pointer_double" and widget.EventDoubleClick then widget.EventDoubleClick(widget, event) end
                if operation == "pointer_up" then widget.IsCapture = false end
            elseif (operation == "click" or operation == "battle_click") and widget.EventClick then
                clickAudio(widget)
                widget.EventClick(widget, {})
            end
        end
    end
    flush()
    if phase == "state_game_main" and state.EventAndroidInputVisibility then state.EventAndroidInputVisibility() end
    return frame()
end

-- The Windows implementations of these service modules call native D3D/Win32 APIs.
-- Loading them inside the Android VM would overwrite the corresponding bindings above.
local imported = {
    ["Core.Vector2"] = Vector2, ["Core.Vector3"] = Vector3, ["Core.Vector4"] = Vector4,
    ["Core.ARGB"] = ARGB, ["Core.XRGB"] = XRGB, ["Core.Path"] = Path,
}
local function schedule(callback, delay)
    local timer = timerManager:AddTimer(delay or 0)
    timer.EventOnTimer = function()
        timerManager:RemoveTimer(timer)
        callback()
    end
    return timer
end
Task = { Schedule = schedule }
Thread = { Quit = function() request("quit") end }
imported["Core.Task"], imported["Core.Thread"] = Task, Thread
class = { import = function(name) return imported[name] end }
loadedScripts["sys/class.lua"] = class
loadedScripts["sys/gui.lua"], loadedScripts["sys/messagebox.lua"], loadedScripts["sys/rpc.lua"] = Gui, MessageBox, rpc
assert(openScript("game_text.lua"), "Missing game_text.lua")()
require("skinF.lua")
require("comFuc.lua")
require("login.lua")
require("sys/modalwindow.lua")
require("setting.lua")
Setting.Init()
config.ProfileStream = request("load_action_profile") or ""
if config.EventLoadProfile then
    -- The desktop dispatches this callback once it exposes a character profile.
    local profile = game.CharacterProfile
    game.CharacterProfile = profile or {}
    config:EventLoadProfile {Details = config.ProfileStream}
    game.CharacterProfile = profile
end
require("escMenu.lua")
showLogin()
return frame()

