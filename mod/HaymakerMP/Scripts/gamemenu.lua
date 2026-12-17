-- Puts "Host Online" / "Online Servers" entries inside the game's OWN menus, built from the game's own widgets.
--   Home menu  BPW_HomeMenu_Main_C : buttons are BPW_ToolTipButton_C (FightCircuitButton, SandBoxButton, ...) in
--                                    WidgetTree.VerticalBox_209 (UE4SS_ObjectDump.txt ~l.125167-125180).
--   Sandbox/pause menu BPW_Sandbox_Menu_C : BPW_HmkrButton_C buttons (KillAll, ClearBodiesButton, ...) in HorizontalBoxes
--                                    (BPW_Sandbox_Menu.hpp, ObjectDump ~l.76930).
-- We find the live widgets by polling FindAllOf (works whenever the class gets loaded, no hook-timing issue), take the
-- parent panel of one of the game's existing buttons (UWidget:GetParent), create our own button with
-- WidgetBlueprintLibrary:Create and UPanelWidget:AddChild it. Clicks:
--   HmkrButtonBase:HandleButtonClicked (native, same hook menu.lua uses) for BPW_HmkrButton,
--   BPW_ToolTipButton_C:BndEvt__..._Button_0_..._OnButtonClickedEvent for the tooltip buttons.
-- Pressing an entry opens our floating panel (menu.openPage) right where the player is looking.
local ue = require("ue")
local net = require("net")
local menu = require("menu")
local pose = require("pose")
local M = {}

local SCAN_EVERY = 1.0
local CLICK_GAP = 0.5

local TOOLTIP_CLASS = "/Game/VRGK/Blueprints/Widgets/BPW_ToolTipButton.BPW_ToolTipButton_C"
local HMKR_CLASS = "/Game/VRGK/Blueprints/Widgets/BPW_HmkrButton.BPW_HmkrButton_C"
local TOOLTIP_CLICK_FN = TOOLTIP_CLASS ..
    ":BndEvt__BPW_ToolTipButton_Button_0_K2Node_ComponentBoundEvent_6_OnButtonClickedEvent__DelegateSignature"

-- Menus we extend. anchors: properties (existing game buttons) whose parent panel receives our buttons.
local TARGETS = {
    { class = "BPW_HomeMenu_Main_C", kind = "tooltip",
      anchors = { "SandBoxButton", "TrainingGymButton", "FightCircuitButton", "RogueLiteButton", "TutorialButton", "SettingsButton" } },
    { class = "BPW_Sandbox_Menu_C", kind = "hmkr",
      anchors = { "KillAll", "ClearBodiesButton", "KeepBodiesBUtton", "AddCombatant", "SingelROunds", "StartButton" } },
}

local records = {}        -- [menuWidgetFullName] = { menu = widget, btns = { {w, name, id, text, desc, act} }, scans = n }
local lastScan, lastClick = 0, 0
local clickHooked, tipHooked, tipTries = false, false, 0
local lastErr = 0

local function logErr(where, err)
    if os.clock() - lastErr > 5 then lastErr = os.clock() ue.log("gamemenu " .. where .. ": " .. tostring(err)) end
end

local function inSession() return net.state == "host" or net.state == "client" end

-- label table for the two entries, depending on whether a session is running
local function labels(id)
    if id == "host" then
        if inSession() then return "Multiplayer Menu", "Server info, map, scores, leave" end
        return "Host Online", "Create a HaymakerMP server"
    end
    if inSession() then return "Scores", "Players in your server" end
    return "Online Servers", "Browse and join servers"
end

local function openFor(id)
    local head, yaw = pose.viewer()
    if not head then return end
    local page
    if id == "host" then page = inSession() and "main" or "host"
    else page = inSession() and "scores" or "browser" end
    menu.openPage(page, head, yaw)
end

local function nameOf(w)
    local ok, n = pcall(function() return w:GetFullName() end)
    return ok and n or nil
end

local function handleClick(w)
    if not ue.valid(w) then return end
    local n = nameOf(w)
    if not n then return end
    for _, rec in pairs(records) do
        for _, b in ipairs(rec.btns) do
            if b.name == n then
                if os.clock() - lastClick < CLICK_GAP then return end
                lastClick = os.clock()
                local ok, err = pcall(openFor, b.id)
                if not ok then logErr("open", err) end
                return
            end
        end
    end
end

local function installClickHooks(wantTip)
    if not clickHooked then
        local ok = pcall(RegisterHook, "/Script/Haymaker.HmkrButtonBase:HandleButtonClicked", function(ctx)
            pcall(function() handleClick(ctx:get()) end)
        end)
        clickHooked = ok
        ue.log("gamemenu: HmkrButton click hook " .. (ok and "installed" or "FAILED"))
    end
    if wantTip and not tipHooked and tipTries < 20 then
        tipTries = tipTries + 1
        local ok = pcall(RegisterHook, TOOLTIP_CLICK_FN, function(ctx)
            pcall(function() handleClick(ctx:get()) end)
        end)
        tipHooked = ok
        if ok or tipTries == 20 then ue.log("gamemenu: tooltip-button click hook " .. (ok and "installed" or "FAILED")) end
    end
end

-- ------------------------------------------------------------------ label

local function setLabel(b, force)
    local title, desc = labels(b.id)
    if not force and b.text == title then return end
    b.text = title
    local w = b.w
    if b.kind == "tooltip" then
        pcall(function() w["Button Main Text"] = FText(title) end)
        pcall(function() w["Button ToolTip text"] = FText(desc) end)
        pcall(function() w.TitleText:SetText(FText(title)) end)
        pcall(function() w.DescText:SetText(FText(desc)) end)
    else
        pcall(function() w:SetText(FText(title)) end)
        pcall(function() w:SetStyle(1) end)   -- EHmkrButtonStyle::MetalCaution: stands out from the game's buttons
    end
end

-- ------------------------------------------------------------------ injection

local function panelKind(p)
    local n = nameOf(p) or ""
    return n:match("^(%S+)")
end

local function findPanel(menuW, anchors)
    for _, a in ipairs(anchors) do
        local ok, parent, anchor = pcall(function()
            local btn = menuW[a]
            if not ue.valid(btn) then return nil end
            local p = btn:GetParent()
            if ue.valid(p) then return p, btn end
            return nil
        end)
        if ok and parent then
            local k = panelKind(parent)
            if k == "VerticalBox" or k == "HorizontalBox" or k == "WrapBox" or k == "UniformGridPanel" then
                return parent, k
            end
        end
    end
    return nil
end

local function createButton(owner, kind)
    local wbl = StaticFindObject("/Script/UMG.Default__WidgetBlueprintLibrary")
    local cls = ue.find(kind == "tooltip" and TOOLTIP_CLASS or HMKR_CLASS)
    if not (ue.valid(wbl) and ue.valid(cls)) then return nil end
    local w = wbl:Create(owner, cls, ue.pc())
    if ue.valid(w) then return w end
    return nil
end

local function inject(menuW, target)
    local panel, pk = findPanel(menuW, target.anchors)
    if not panel then return nil end
    local rec = { menu = menuW, btns = {}, scans = 0, panel = panel }
    for _, id in ipairs({ "host", "browser" }) do
        local w = createButton(menuW, target.kind)
        if w then
            panel:AddChild(w)
            local b = { w = w, id = id, kind = target.kind, name = nameOf(w) }
            pcall(function()
                local slot = w.Slot
                if ue.valid(slot) and pk == "VerticalBox" then slot:SetPadding({ Left = 0, Top = 6, Right = 0, Bottom = 0 }) end
            end)
            setLabel(b, true)
            rec.btns[#rec.btns + 1] = b
        end
    end
    if #rec.btns == 0 then return nil end
    ue.log(string.format("gamemenu: added %d button(s) to %s (%s)", #rec.btns, target.class, pk))
    return rec
end

local function recAlive(rec)
    if not (rec and ue.valid(rec.menu)) then return false end
    for _, b in ipairs(rec.btns) do
        if not ue.valid(b.w) then return false end
        local ok, parent = pcall(function() return b.w:GetParent() end)
        if not (ok and ue.valid(parent)) then return false end
    end
    return true
end

local function scan()
    for _, target in ipairs(TARGETS) do
        local list = FindAllOf(target.class)
        if list then
            for _, mw in pairs(list) do
                if ue.valid(mw) then
                    local name = nameOf(mw)
                    if name and not name:find("Default__", 1, true) then
                        local rec = records[name]
                        if rec and recAlive(rec) then
                            rec.scans = rec.scans + 1
                            -- the game's own Construct/UpdateTextBox may rewrite our text right after AddChild
                            for _, b in ipairs(rec.btns) do setLabel(b, rec.scans <= 3) end
                        else
                            -- Rebuilding: take out whatever is left of our old buttons first, or the menu ends up
                            -- with two sets of them.
                            if rec then
                                for _, b in ipairs(rec.btns) do
                                    if ue.valid(b.w) then pcall(function() b.w:RemoveFromParent() end) end
                                end
                            end
                            records[name] = nil
                            local ok, r = pcall(inject, mw, target)
                            if ok and r then
                                records[name] = r
                                installClickHooks(target.kind == "tooltip")
                            elseif not ok then logErr("inject " .. target.class, r) end
                        end
                    end
                end
            end
        end
    end
    for name, rec in pairs(records) do          -- forget menus the game destroyed
        if not ue.valid(rec.menu) then records[name] = nil end
    end
end

-- Call every frame from main.lua; does its work about once per second.
function M.tick(me)
    local now = os.clock()
    if now - lastScan < SCAN_EVERY then return end
    lastScan = now
    local ok, err = pcall(scan)
    if not ok then logErr("scan", err) end
end

return M
