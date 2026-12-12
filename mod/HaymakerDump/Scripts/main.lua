-- HaymakerDump: reflection dumps for Haymaker without a numpad.
--   Ctrl+K : objects + jmap + usmap + C++ headers
--   Auto   : if Mods/HaymakerDump/autodump.flag exists, runs the same dumps once
--            AUTO_DELAY_MS after load, then deletes the flag.
local AUTO_DELAY_MS = 45000
-- Resolve this mod's folder from the script path (process cwd is not the ue4ss folder).
local src = debug.getinfo(1, "S").source:gsub("^@", ""):gsub("\\", "/")
local MOD_DIR = src:match("^(.*/)Scripts/[^/]+$") or "Mods/HaymakerDump/"

local function log(msg) print("[HaymakerDump] " .. msg .. "\n") end

local function safe(name, fn)
    local t0 = os.clock()
    local ok, err = pcall(fn)
    log(string.format("%s: %s (%.1fs)", name, ok and "done" or ("FAILED " .. tostring(err)), os.clock() - t0))
end

local function run_dumps()
    log("starting dumps")
    safe("DumpAllObjects", function() DumpAllObjects() end)
    safe("DumpJMAP", function() DumpJMAP() end)
    safe("DumpUSMAP", function() DumpUSMAP() end)
    safe("GenerateSDK", function() GenerateSDK() end)
    log("all dumps finished")
end

RegisterKeyBind(Key.K, { ModifierKey.CONTROL }, run_dumps)

local flag = io.open(MOD_DIR .. "autodump.flag", "r")
if flag then
    flag:close()
    log("autodump flag found; dumping in " .. AUTO_DELAY_MS / 1000 .. "s")
    ExecuteWithDelay(AUTO_DELAY_MS, function()
        os.remove(MOD_DIR .. "autodump.flag")
        run_dumps()
    end)
end

log("loaded from " .. MOD_DIR .. ". Ctrl+K = dump everything")
