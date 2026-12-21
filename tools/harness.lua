-- Offline harness: fake DCS export environment, capture what the export script sends.
local SCRATCH = arg[1]
local SCRIPT = arg[2]
package.cpath = package.cpath .. ';.\\bin\\lua-?.dll;.\\bin\\?.dll'
package.path = package.path .. ';.\\LuaSocket\\?.lua'
package.loaded.lfs = { writedir = function() return SCRATCH .. '/' end }
log = { INFO = 1, ERROR = 2, write = function(a, b, c) print('LOG', a, c) end }
local socket = require('socket')

local SEP = string.rep('-', 41) .. '\n'
local function ind(list)
  local out = {}
  for _, pair in ipairs(list) do out[#out + 1] = SEP .. pair[1] .. '\n' .. pair[2] .. '\n' end
  return table.concat(out)
end

local current = {}
local planes = {
  ['FA-18C_hornet'] = { [6] = ind{ {'UFC_MainDummy',''}, {'UFC_mask',''}, {'UFC_OptionDisplay1','AUTO'}, {'UFC_OptionCueing1',':'},
      {'UFC_OptionDisplay2','CPL '}, {'UFC_OptionCueing2',''}, {'UFC_OptionDisplay3','    '}, {'UFC_OptionDisplay4','ON  '}, {'UFC_OptionCueing4',':'},
      {'UFC_OptionDisplay5','BARO'}, {'UFC_ScratchPadString1Display','~'}, {'UFC_ScratchPadString2Display','N'}, {'UFC_ScratchPadNumberDisplay',' 251.000'},
      {'UFC_Comm1Display','`5'}, {'UFC_Comm2Display',' G'} },
    [5] = ind{ {'txt_RPM_L','65'}, {'txt_RPM_R','66'}, {'txt_TEMP_L','345'}, {'txt_TEMP_R','350'}, {'txt_FF_L','12'}, {'txt_FF_R','13'}, {'txt_OilPress_L','80'}, {'txt_OilPress_R','85'}, {'txt_BINGO','3000'}, {'txt_FUEL_UP','10230T'}, {'txt_FUEL_DOWN','6520I'}, {'txt_CLOCK_H','12'}, {'txt_CLOCK_M','34'}, {'txt_CLOCK_S','56'} } },
  ['AH-64D_BLK_II'] = {
    [15] = ind{ {'Standby_text','CPG KU TEXT'} }, [16] = ind{ {'Standby_text','PPOS 11SPS1234567890'} },
    [18] = ind{ {'Radio_VHF','VHF'}, {'Rts_VHF_','<'}, {'Squelch_VHF','*'}, {'Frequency_VHF','127.500'}, {'Frequency_Standby_VHF','121.500'},
      {'Radio_UHF','UHF'}, {'Frequency_UHF','305.000'}, {'Frequency_Standby_UHF','243.000'},
      {'Frequency_FM1','30.000'}, {'Frequency_Standby_FM1','41.500'}, {'Frequency_FM2','30.025'}, {'Frequency_Standby_FM2','30.000'}, {'WarningList_1','ENGINE 1 OUT'}, {'CautionList_1','GEN 1 FAIL'}, {'CautionList_2','FUEL LOW FWD'}, {'AdvisoryList_1','APU ON'}, {'AdvisoryList_2','ATTITUDE HOLD'}, {'AdvisoryList_3','PITOT HEAT'}, {'Fuel_','1890'}, {'Transponder_MC','NORM'}, {'Transponder_MODE_3A','1200'}, {'Watch_','12:34:56'}, {'StopWatch_','0:00:00'} },
    [19] = ind{ {'Radio_VHF','VHF'}, {'Frequency_VHF','999.999'} } },
  ['CH-47Fbl1'] = { [0] = ind{ {'pg_title_COMM','COMM'}, {'scratch_text','LEFT'} },
    [1] = ind{ {'pg_title_FD_SELECT','FD SELECT'}, {'page_curr','2'}, {'page_slash','/'}, {'page_total','2'}, {'SPEED_field','GA SPEED'}, {'SPEED_left_bracket','['}, {'SPEED_value','A123'}, {'SPEED_right_bracket',']'}, {'ALTITUDE_field','GA ALTITUDE'}, {'ALTITUDE_value','-1234'}, {'ALTITUDE_units','FT'}, {'AOB_LIMIT_field','BANK ANGLE LIMIT'}, {'AOB_LIMIT_value','22'}, {'scratch_right_bracket',']'}, {'scratch_left_bracket','['}, {'scratch_text','A123'}, {'annunciation','IDENT'} } },
  ['C-130J-30'] = { [9] = ind{ {'cni_title','COMM TUNE'}, {'{1234-guid}','UHF1 251.000'}, {'cni_scratchpad','251.0\194\176'} } },
  ['A-10C_2'] = {},
  ['F-16C_50'] = {},
}

function list_indication(id) return current[id] or '' end
local ownName
function LoGetSelfData() return ownName and { Name = ownName, Heading = math.rad(50.6), LatLongAlt = { Lat = 41.620833, Long = 41.6, Alt = 3810 } } or nil end
local modelTime, simFuelNow = 296.4, 5000
function LoGetEngineInfo() return { fuel_internal = simFuelNow, fuel_external = 0, RPM = { left = 94.6, right = 95.2 }, Temperature = { left = 612, right = 618 }, FuelConsumption = { left = 0.151, right = 0.149 }, HydraulicPressure = { left = 3000, right = 2990 } } end
function LoGetVectorWindVelocity() return { x = 0, y = 0, z = 7.7 } end      -- air moving east: wind from 270 at 15 kt
function LoGetBasicAtmospherePressure() return 760 end
function LoGetIndicatedAirSpeed() return 61.7 end
function LoGetAltitudeAboveSeaLevel() return 3810 end
function LoGetAltitudeAboveGroundLevel() return 457 end
function LoGetMagneticYaw() return math.rad(44.6) end
function LoGetVerticalVelocity() return -2.54 end
function LoGetMissionStartTime() return 45000 end
function LoGetModelTime() return modelTime end
function get_param_handle() return { get = function() return 0 end } end
local tuned = {}
cniKeys = {}
function GetDevice(id)
  return setmetatable({}, { __index = {
    get_frequency = function() return tuned[id] or (100000000 + id * 1000000) end,
    set_frequency = function(_, hz) tuned[id] = hz end,
    SetCommand = function(_, command, value) worked = 'device ' .. id .. ' command ' .. command .. ' value ' .. tostring(value) end,
    performClickableAction = function(_, command, value) if value == 1 then cniKeys[#cniKeys + 1] = command end end } })
end

-- something already hooked, to check chaining
local upstreamCalls = 0
function LuaExportAfterNextFrame() upstreamCalls = upstreamCalls + 1 end

local receiver = socket.udp()
receiver:settimeout(0.5)
assert(receiver:setsockname('127.0.0.1', tonumber(arg[3]) or 42190))

dofile(SCRIPT)

for _, name in ipairs{ 'FA-18C_hornet', 'AH-64D_BLK_II', 'CH-47Fbl1', 'C-130J-30', 'A-10C_2', 'F-16C_50' } do
  ownName = name
  current = planes[name]
  socket.sleep(0.3)
  LuaExportAfterNextFrame()
  local packet = receiver:receive()
  print('================ ' .. name)
  for line in tostring(packet):gmatch('[^\n]+') do
    local row = line:match('^l (.*)$')
    if row then print('|' .. row .. '| ' .. #row) else print(line) end
  end
end
-- the app asking for a radio to be set: reply to where the script sends from
ownName = 'FA-18C_hornet'; current = planes[ownName]
socket.sleep(0.3); LuaExportAfterNextFrame()
local _, ip, port = receiver:receivefrom()
receiver:sendto('tune 1 305000', ip, port); receiver:sendto('tune 2 127500', ip, port); receiver:sendto('tune 9 111111', ip, port)
socket.sleep(0.3); LuaExportAfterNextFrame()
print('================ after tune'); print(receiver:receive())
receiver:sendto('swap', ip, port)
socket.sleep(0.3); LuaExportAfterNextFrame()
print('================ after swap (COM2 back to 139)'); print((receiver:receive():match('l COM2[^\n]*')))
receiver:sendto('swap', ip, port)
socket.sleep(0.3); LuaExportAfterNextFrame()
print('================ after second swap (COM2 127.5 again)'); print((receiver:receive():match('l COM2[^\n]*')))
-- fuel time: 5000 dropping 1 a second -> about 1+22 after a minute
ownName = 'CH-47Fbl1'; current = planes[ownName]
for step = 1, 14 do
  modelTime = modelTime + 5; simFuelNow = simFuelNow - 5
  socket.sleep(0.3); LuaExportAfterNextFrame()
  local packet = receiver:receive()
  if step == 2 or step == 14 then print('================ fuel time, step ' .. step); print(packet) end
end
-- the engine page, and "back <radio>"
for _, name in ipairs{ 'FA-18C_hornet', 'AH-64D_BLK_II', 'CH-47Fbl1' } do
  ownName = name; current = planes[name]
  socket.sleep(0.3); LuaExportAfterNextFrame()
  local packet, ip, port = receiver:receivefrom()
  print('================ engine page in ' .. name)
  for line in (packet or ''):gmatch('\np (%a+ [^\n]*)') do print('   |' .. line .. '|') end
  if name == 'CH-47Fbl1' then
    local first = (packet or ''):match('l (UHF [%d%.]+)')
    receiver:sendto('tune 1 243000', ip, port); socket.sleep(0.3); LuaExportAfterNextFrame(); local guard = (receiver:receive() or ''):match('l (UHF [%d%.]+)')
    receiver:sendto('tune 2 121500', ip, port); socket.sleep(0.3); LuaExportAfterNextFrame(); receiver:receive()
    receiver:sendto('back 1', ip, port); socket.sleep(0.3); LuaExportAfterNextFrame(); local back = (receiver:receive() or ''):match('l (UHF [%d%.]+)')
    print('================ guard then back on radio 1 (radio 2 tuned in between):', first, '->', guard, '->', back)
  end
end
-- the radar warning receiver: nothing, a lock, a launch
do
  ownName = 'FA-18C_hornet'; current = planes[ownName]
  local function seen()
    socket.sleep(0.3); LuaExportAfterNextFrame()
    return tostring(((receiver:receive() or ''):match('\nt (%a+)')))
  end
  local quiet = seen()
  function LoGetTWSInfo() return { Mode = 0, Emitters = { { ID = 1, SignalType = 'scan' }, { ID = 2, SignalType = 'lock', Azimuth = 0.5 } } } end
  local lock = seen()
  function LoGetTWSInfo() return { Mode = 0, Emitters = { { ID = 2, SignalType = 'lock' }, { ID = 3, SignalType = 'missile_radiation' }, { ID = 4, SignalType = 'lock' } } } end
  local launch = seen()
  LoGetTWSInfo = nil
  print('================ threat line: quiet / lock / launch / no receiver ->', quiet, lock, launch, seen())
end
-- a cockpit control asked for by the app
do
  ownName = 'FA-18C_hornet'; current = planes[ownName]
  socket.sleep(0.3); LuaExportAfterNextFrame()
  local packet, ip, port = receiver:receivefrom()
  receiver:sendto('ctl 12 3005 0.1', ip, port); socket.sleep(0.3); LuaExportAfterNextFrame(); receiver:receive()
  print('================ ctl 12 3005 0.1 ->', worked, '| root line:', (packet or ''):match('\nroot ([^\n]*)'))
end
-- fuel as a share of a full load becomes pounds in the C-130J and CH-47F
local weight = simFuelNow
simFuelNow = 0.6045
for _, name in ipairs{ 'C-130J-30', 'CH-47Fbl1', 'A-10C_2' } do
  ownName = name; current = planes[name]
  socket.sleep(0.3); LuaExportAfterNextFrame()
  local packet = receiver:receive() or ''
  print('================ fuel at 60.45 % in ' .. name .. ' ->', packet:match('l (FUEL [^\n]*)'))
end
simFuelNow = weight
-- C-130J: tuning goes through CNI key presses
ownName = 'C-130J-30'; current = planes[ownName]
socket.sleep(0.3); LuaExportAfterNextFrame()
local _, herculesIp, herculesPort = receiver:receivefrom()
receiver:sendto('tune 2 135000', herculesIp, herculesPort)
for _ = 1, 40 do socket.sleep(0.08); LuaExportAfterNextFrame(); receiver:receive() end
print('================ C-130J tune VHF1 135.000: CNI keys pressed ->', table.concat(cniKeys, ' '))
print('   expected: 3074 3013 3031 3033 3035 3040 3030 3030 3030 3009')
-- SimAppPro's DED request must get nothing outside the F-16, and the real display inside it
-- asked the way SimAppPro's own script does it: a file called wwtExport.lua runs the request through pcall
local stand = io.open(SCRATCH .. '/wwtExport.lua', 'w')
stand:write("return function()\n  local f = loadstring('return list_indication(6);')\n  local ok, result = pcall(f)\n  return result\nend\n")
stand:close()
local simAppPro = dofile(SCRATCH .. '/wwtExport.lua')
planes['F-16C_50'][6] = 'THE F-16 DED'
for _, name in ipairs{ 'FA-18C_hornet', 'F-16C_50' } do
  ownName = name; current = planes[name]
  socket.sleep(0.3); LuaExportAfterNextFrame(); receiver:receive()
  print('================ SimAppPro DED request in ' .. name .. ' ->', (tostring(simAppPro()):sub(1, 30):gsub('\n', ' ')))
  print('   same display read by anything else ->', (tostring(list_indication(6)):sub(1, 30):gsub('[\n-]', '')))
end
ownName = nil
socket.sleep(0.3)
LuaExportAfterNextFrame()
print('================ no aircraft'); print(receiver:receive())
LuaExportStop()
print('stop ->', receiver:receive())
print('upstream calls', upstreamCalls)
