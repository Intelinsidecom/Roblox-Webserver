-- Pants v1.0.1

-- Token template rendered by the arbiter (via /renderpants).
-- NOTE: the built-in script does baseUrl .. "asset/?id=", so baseUrl must keep its trailing slash.
local assetUrl = %baseUrl% .. "/asset/?id=" .. %assetId%
local fileExtension = %fileExtension%
local x = %x%
local y = %y%
local baseUrl = %baseUrl% .. "/"
local mannequinId = 1785197

pcall(function() game:GetService("ContentProvider"):SetBaseUrl(baseUrl) end)
game:GetService("ScriptContext").ScriptsDisabled = true

local mannequin = game:GetObjects(baseUrl.. "asset/?id=" .. tostring(mannequinId))[1]
mannequin.Humanoid.DisplayDistanceType = Enum.HumanoidDisplayDistanceType.None
mannequin.Parent = workspace

local pants = game:GetObjects(assetUrl)[1]
pants.Parent = mannequin

return game:GetService("ThumbnailGenerator"):Click(fileExtension, x, y, --[[hideSky = ]] true)