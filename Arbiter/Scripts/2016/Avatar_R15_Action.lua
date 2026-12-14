-- Avatar v1.0.1
-- This is the thumbnail script for R6 avatars. Straight up and down, with the right arm out if they have a gear.
--
-- NOTE: this lives at Scripts/2016/Avatar_R15_Action.lua on purpose: when Rendering:Year=2016,
-- FileScriptProvider resolves ScriptName "Avatar_R15_Action" here FIRST, before the root script.
-- 2016 RCC has no R15 support (no LoadCharacterBlocking, no HumanoidRigType), so the year-2016
-- override renders a plain R6 character instead of the root R15 action-pose script.
-- Do not "rename to match": the filename IS the ScriptName lookup key.

baseUrl, characterAppearanceUrl, fileExtension, x, y = %baseUrl%, %characterAppearanceUrl%, %fileExtension%, %x%, %y%

pcall(function() game:GetService("ContentProvider"):SetBaseUrl(baseUrl) end)
game:GetService("ScriptContext").ScriptsDisabled = true 

local player = game:GetService("Players"):CreateLocalPlayer(0)
player.CharacterAppearance = characterAppearanceUrl
player:LoadCharacter(false)

-- Fix gear on /Asset/CharacterFetch.ashx
for _, child in pairs(player.Backpack:GetChildren()) do
	child.Parent = player.Character
end

-- Raise up the character's arm if they have gear.
if player.Character then
	for _, child in pairs(player.Character:GetChildren()) do
		if child:IsA("Tool") then
			player.Character.Torso["Right Shoulder"].CurrentAngle = math.rad(90)
			break
		end
	end
end

return game:GetService("ThumbnailGenerator"):Click(fileExtension, x, y, true, true)