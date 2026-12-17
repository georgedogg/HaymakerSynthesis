-- Exercise the shipping Lua bridge with fake VR hands and no Unreal process.
MOD_DIR = "build/test-interactions/"
package.path = "mod/HaymakerMP/Scripts/?.lua;" .. package.path
local clock, x, releases, sent = 10, 0, 0, {}
os.clock = function() return clock end
local function vec(a,b,c) return {X=a,Y=b,Z=c} end
local function zero() return vec(0,0,0) end
local rot = function() return {Yaw=0,Pitch=0,Roll=0} end
local hand = { K2_GetActorLocation=function() return vec(x,0,160) end,
    K2_GetActorRotation=rot, GetVelocity=zero, Release=function(self)
        self["Grabbed Actor"]=nil
        releases=releases+1
    end }
local pawn = {HandRight=hand, Camera={ K2_GetComponentLocation=function() return vec(0,0,170) end,
    K2_GetComponentRotation=rot }, K2_GetActorLocation=zero}
local net = { state="client", localId=1, remotes={}, send=function(s) sent[#sent+1]=s end, dec=function(s) return s end }
package.loaded.net=net
package.loaded.ue={vec=vec,log=print,valid=function(o) return type(o)=="table" end,
    pawn=function() return pawn end,find=function() return {} end,
    rot2quat=function() return 0,0,0,1 end,quat2rot=rot,
    math=function() return {RLerp=rot} end}
package.loaded.maps={loading=function() return false end}
package.loaded.worldsync={tick=function() end}
package.loaded.avatars={list={[2]={torsoCenter=vec(35,0,112)}},HEAD_R=12,TORSO_R=18,TORSO_H=60,flash=function() end}
local pose, fighters = require("pose"), require("fighters")
for i=1,4 do
    fighters.selected=i
    local line, sample=pose.read()
    assert(fighters.index(sample.flags)==i and tonumber(line:match("(%d+)$"))==sample.flags)
end
clock=clock+0.025
x=55
local _, me=pose.read()
assert(math.abs(me.rvel.X-2200)<1 and me.prevR.X==0)
net.remotes[2]={id=2,pose={0,0,0,0,28,0,160},posture=0,time=42}
require("combat").detect(me)
assert(sent[1] and sent[1]:match("^H 2 1 0 "), "swept punch missed opponent")
local enemies=require("enemies")
enemies.onAnnounce({"E","ENEMY",7,"Enemy","Body","","","",0,1,100,100,0,0})
enemies.onPose({"EN",7,0,28,0,0,0,0,0,1,1,4,28,0,160,0,0,0,1,1234})
-- Stub just the rendered puppet, preserving the real network pose and hit test.
for i=1,30 do
    local name, data=debug.getupvalue(enemies.detect,i)
    if name=="C" then data.puppets[7]={lastRoot={28,0,0}} break end
end
enemies.detect(me)
assert(sent[2] and sent[2]:match("^EC 7 1 0 .* 1234 "), "swept punch missed NPC")
clock=clock+0.01
x=-70
local _, jumped=pose.read()
assert(jumped.prevR==nil and jumped.rvel.X==0, "tracking jump became a punch")
local items=require("items")
local actor={GetFullName=function() return "weapon" end, IsA=function() return false end,
    K2_GetActorLocation=zero,K2_GetActorRotation=rot,GetVelocity=zero,K2_SetActorLocationAndRotation=function() end}
local e={actor=actor,id=1,key="weapon",localAuth=true,heldHere=true,lastSent=0,still=0}
items.byId[1],items.byActor.weapon=e,e
hand["Grabbed Actor"]=actor
local state={"O",1,0,0,0,0,0,0,0,1,0,0,0,1}
items.onState(state)
items.tick(true)
assert(releases==1 and e.follow.held and not e.localAuth and #sent==2, "grip did not yield")
state[14]=2
items.onState(state)
clock=clock+0.05
items.tick(true)
hand["Grabbed Actor"]=actor
clock=clock+0.005
items.tick(true)
assert(e.localAuth and e.heldHere and sent[3]:match(" 1$"), "handoff failed")
hand["Grabbed Actor"]=nil
clock=clock+0.005
items.tick(true)
assert(sent[4]:match(" 0$"), "release delayed")
print("Fighters, tracking, PvP, NPC strikes and contested grips passed")
