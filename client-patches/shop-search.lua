-- Loaded in the original Shop module. Create controls only when the shop opens.
local panel, pages, pager, mainTab, subTab = ...
local originalShow = Show
local originalCall = rpc.safecall
local keyword, requestNumber = "", 0
local searchBox

local function updatePager(page, count)
  AvatarStarShopPaging = true
  local ok, err = pcall(function()
    pager.PageCount = count
    pager.CurrIndex = page
  end)
  AvatarStarShopPaging = false
  if not ok then error(err) end
end

local function search()
  keyword = (searchBox.Text or ""):match("^%s*(.-)%s*$")
  for _, tabs in ipairs(pages) do
    for _, page in ipairs(tabs) do
      page[1], page[2] = 1, 1
    end
  end
  updatePager(1, 1)
  RequestBuyList()
end

local function createControls()
  local input = Gui.Textbox {
    Location = Vector2(22, 682),
    Size = Vector2(172, 30),
    MaxLength = 48,
    FontSize = 16,
  }(nil, nil)
  local submit = Gui.Button {
    Location = Vector2(201, 678),
    Size = Vector2(74, 37),
    Text = GetUTF8Text("UI_common_Search"),
  }(nil, nil)
  local reset = Gui.Button {
    Location = Vector2(280, 678),
    Size = Vector2(74, 37),
    Text = GetUTF8Text("UI_common_Initialize"),
  }(nil, nil)
  input.EventValueEnter = search
  submit.EventClick = search
  reset.EventClick = function()
    input.Text = ""
    search()
  end
  input.Parent, submit.Parent, reset.Parent = panel, panel, panel
  searchBox = input
end

-- Keep the original pagination, rendering and purchase callbacks.
AvatarStarShopListRpc = {
  safecall = function(interface, args, callback, failed, class)
    requestNumber = requestNumber + 1
    local request = requestNumber
    local query = keyword
    if query ~= "" then
      args.q = query
      if interface == "get_freshman_item_list" then
        interface = "shop_item_list"
        args.t, args.st, args.sellState, args.currency = 2, "", nil, nil
      end
    end
    originalCall(interface, args, function(data)
      if request ~= requestNumber then return end
      if query ~= "" then
        local current = pages[mainTab.SelectedIndex + 1][subTab.SelectedIndex + 1]
        current[1], current[2] = data.page, data.pages
        updatePager(data.page, data.pages)
      end
      callback(data)
    end, failed, class)
  end,
}

function Show(parent)
  originalShow(parent)
  if not searchBox then createControls() end
end
