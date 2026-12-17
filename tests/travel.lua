-- Run with Lua 5.4 from the repository root. Stub UE4SS and drive the actual main loop.
local function noop() end
local function stub(t) return setmetatable(t or {}, {__index=function() return noop end}) end
local now, current, busy, frame, nextState = 10, 0, false
os.clock = function() return now end
Key, ModifierKey, RegisterKeyBind = {}, {}, noop
function ExecuteInGameThreadWithDelay(ms, fn) if ms == 5000 then fn() end end
function LoopInGameThreadAfterFrames(_, fn) frame = fn end
local sent, active, menuTicks, errors = {}, false, 0, {}
local gi = {IsLevelLoading=function() return busy end}
local function level(n) current = n gi["Current Level"] = current end
level(0)
gi["load map "] = function(_, n) level(n) end
local modules = package.loaded
modules.ue = stub({gi=function() return gi end, valid=function(x) return x ~= nil end,
    log=function(line) if line:find("tick error") then errors[#errors+1]=line end end})
modules.net = stub({state="offline", map="LvOctagon", isHost=true, remotes={},
    send=function(line) sent[line] = (sent[line] or 0)+1 end, enc=function(s) return s end,
    tick=function() if nextState then modules.net.state, nextState = nextState, nil end end})
modules.pose = stub({read=function() return "P" end})
modules.items = stub({tick=function(a) active=a end})
modules.menu = stub({tick=function() menuTicks=menuTicks+1 end})
modules.avatars = stub({list={}})
for _, name in ipairs({"gamemenu","combat","enemies","mma"}) do modules[name]=stub() end
package.path = "mod/HaymakerMP/Scripts/?.lua;" .. package.path
dofile("mod/HaymakerMP/Scripts/main.lua")
nextState = "host"
frame()
assert(current == 15 and active, "join should load Octagon immediately")
now = 13
frame()
assert(sent.P == 1)
busy = true
now = 16
frame()
assert(not active and sent.P == 1)
busy = false
level(0)
now = 19
frame()
assert(sent["MAP LvHome"] == 1 and current == 0, "host must be able to return home")
nextState = "offline"
now = 22
frame()
assert(not active and sent["MAP LvHome"] == 1 and menuTicks == 5)
assert(#errors == 0, table.concat(errors))
print("Session transitions passed")
