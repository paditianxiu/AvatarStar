local function original() end

local function install()
    local marker = "/costumes/pack.mounted"
    assert(Path and Path.MountVFS and Path.Exists, "Core.Path is unavailable")
    if not Path.Exists(marker) then
        local filename = "./AvatarStar_costumes.pde"
        assert(Path.MountVFS("/", filename, "kVirtualRead", 2), "Cannot mount " .. filename)
        assert(Path.Exists(marker), "Costume archive marker is missing")
    end
end

local ok, err = pcall(install)
local message = ok and "Costume resource archive mounted successfully" or ("Costume resource archive: " .. tostring(err))
print(message)
if io and io.open then
    local opened, file = pcall(io.open, "./costume-pack-status.log", "w")
    if opened and file then
        pcall(file.write, file, message .. "\n")
        pcall(file.close, file)
    end
end
return original(...)
