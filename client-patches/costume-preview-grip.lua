-- Already equipped imported costumes carry a distinct hidden base skin.
local fill = ComFuc.FillInfoByData
assert(type(fill) == 'function')
ComFuc.FillInfoByData = function(info, data)
    local original = info.third_person_skeleton
    local result = fill(info, data)
    local skin = data.skin
    local imported = type(skin) == 'table' and skin[1] == 'fca_hidden_skin'
        or type(skin) == 'string' and skin:match([=[^%s*{%s*['"]fca_hidden_skin['"]]=]) ~= nil
    if imported then
        info.third_person_skeleton = '/skeleton/fca_preview.skel'
    elseif original == '/skeleton/fca_preview.skel' then
        info.third_person_skeleton = '/skeleton/basemodel.skel'
    end
    return result
end


