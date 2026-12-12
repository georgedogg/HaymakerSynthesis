-- Runtime probes used to verify assumptions about the game before relying on them.
-- Enabled by flag files in the mod folder; results go to UE4SS.log with a [HaymakerMP] prefix.
local ue = require("ue")
local M = {}

local function fmtv(v) return string.format("(%.1f, %.1f, %.1f)", v.X, v.Y, v.Z) end

function M.describe_world()
    local w = ue.world()
    if not ue.valid(w) then ue.log("diag: no world") return end
    ue.log("diag: world = " .. w:GetFullName())
    local ok = pcall(function()
        w.StreamingLevels:ForEach(function(_, e)
            local sl = e:get()
            if ue.valid(sl) then
                local loaded = false
                pcall(function() loaded = sl:IsLevelLoaded() end)
                local pkg = "?"
                pcall(function() pkg = sl.PackageNameToLoad:ToString() end)
                if pkg == "None" or pkg == "?" then pcall(function() pkg = sl:GetWorldAssetPackageName():ToString() end) end
                ue.log(string.format("diag:   streaming %s loaded=%s visible=%s", pkg, tostring(loaded), tostring(sl.bShouldBeVisible)))
            end
        end)
    end)
    if not ok then ue.log("diag: could not enumerate streaming levels") end
end

function M.describe_pawn()
    local pawn = ue.pawn()
    if not pawn then ue.log("diag: no pawn") return end
    ue.log("diag: pawn = " .. pawn:GetFullName())
    local ok, err = pcall(function()
        local cam = pawn.VRCameraComponent
        ue.log("diag:   camera loc " .. fmtv(cam:K2_GetComponentLocation()) .. " rot yaw " .. string.format("%.1f", cam:K2_GetComponentRotation().Yaw))
        ue.log("diag:   actor loc " .. fmtv(pawn:K2_GetActorLocation()))
        local hl, hr = pawn.HandLeft, pawn.HandRight
        if ue.valid(hl) then ue.log("diag:   left hand " .. hl:GetFullName() .. " " .. fmtv(hl:K2_GetActorLocation()) .. " vel " .. fmtv(hl:GetVelocity())) end
        if ue.valid(hr) then ue.log("diag:   right hand " .. fmtv(hr:K2_GetActorLocation())) end
        ue.log(string.format("diag:   health %.1f", pawn:GetHealth()))
    end)
    if not ok then ue.log("diag: pawn read failed: " .. tostring(err)) end
end

-- Map the MapNames enum to real levels: load each value, wait, record what loaded.
function M.scan_maps(first, last, waitMs, done)
    local gi = ue.gi()
    if not ue.valid(gi) then ue.log("diag: no game instance") return end
    local n = first
    local function step()
        if n > last then ue.log("diag: map scan finished") if done then done() end return end
        ue.log("diag: ===== load map " .. n)
        local ok, err = pcall(function() gi["load map "](gi, n) end)
        if not ok then ue.log("diag: load map " .. n .. " failed: " .. tostring(err)) end
        ExecuteInGameThreadWithDelay(waitMs, function()
            ue.log("diag: after load map " .. n)
            M.describe_world()
            M.describe_pawn()
            n = n + 1
            step()
        end)
    end
    step()
end

function M.test_spawn()
    local pawn = ue.pawn()
    if not pawn then ue.log("diag: spawn test needs a pawn") return end
    local cam = pawn.VRCameraComponent
    local loc = cam:K2_GetComponentLocation()
    local fwd = cam:GetForwardVector()
    local at = ue.vec(loc.X + fwd.X * 120, loc.Y + fwd.Y * 120, loc.Z)
    local smaCls = ue.find("/Script/Engine.StaticMeshActor")
    local a = ue.spawn(smaCls, at)
    if not a then ue.log("diag: StaticMeshActor spawn FAILED") return end
    local ok, err = pcall(function()
        local smc = a.StaticMeshComponent
        smc:SetMobility(2)
        smc:SetStaticMesh(ue.find("/Engine/BasicShapes/Sphere.Sphere"))
        a:SetActorScale3D(ue.vec(0.25, 0.25, 0.25))
    end)
    ue.log("diag: sphere spawned at " .. fmtv(at) .. " mesh ok=" .. tostring(ok) .. " " .. tostring(err or ""))

    local holderCls = ue.find("/Game/Blueprints/BP_WidgetHolder.BP_WidgetHolder_C")
    local btnCls = ue.find("/Game/VRGK/Blueprints/Widgets/BPW_HmkrButton.BPW_HmkrButton_C")
    ue.log("diag: holder class " .. tostring(holderCls ~= nil) .. " button class " .. tostring(btnCls ~= nil))
    local h = ue.spawn(holderCls, ue.vec(at.X, at.Y, at.Z + 40), { Pitch = 0, Yaw = cam:K2_GetComponentRotation().Yaw + 180, Roll = 0 })
    if not h then ue.log("diag: widget holder spawn FAILED") return end
    local ok2, err2 = pcall(function()
        local wbl = StaticFindObject("/Script/UMG.Default__WidgetBlueprintLibrary")
        local w = wbl:Create(h, btnCls, ue.pc())
        ue.log("diag: button widget " .. (ue.valid(w) and w:GetFullName() or "nil"))
        w:SetText(FText("HaymakerMP test"))
        h.Widget:SetWidget(w)
        h.Widget:SetDrawSize({ X = 500, Y = 120 })
        h.Widget:SetVisibility(true, true)
        ue.log("diag: widget component widget = " .. tostring(ue.valid(h.Widget:GetUserWidgetObject())))
    end)
    ue.log("diag: widget button ok=" .. tostring(ok2) .. " " .. tostring(err2 or ""))
end

return M
