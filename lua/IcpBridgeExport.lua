-- ICP Bridge export script
-- Lives in Saved Games\DCS\Scripts\IcpBridge\ and is loaded by one line in Scripts\Export.lua.
-- It reads the cockpit and sends one screen of text to the ICP Bridge app on this PC, and it sets a radio
-- frequency when the app asks (COM1 / COM2 on the ICP, then the keypad and ENTR).
-- Nothing in the DCS install folder is touched, so the integrity check is not affected.
--
-- One screen per aircraft, five lines: the radios, then fuel and engines.
-- In the F-16C nothing is sent, so SimAppPro can draw the real DED.

-- The app writes the settings marked "from the app" into config.lua next to this file.
local CFG = {
  host      = '127.0.0.1',
  port      = 42190,
  interval  = 0.1,      -- seconds between updates
  cols      = 24,       -- from the app: letters per line
  dump      = true,     -- from the app: write what the cockpit offers to Logs\IcpBridge-dump-<aircraft>.txt
}

package.path  = package.path  .. ';.\\LuaSocket\\?.lua'
package.cpath = package.cpath .. ';.\\LuaSocket\\?.dll'
local socket = require('socket')
local lfs = require('lfs')

local SEPARATOR = string.rep('%-', 41) .. '\n'
local MAX_INDICATOR = 40
local HERE = lfs.writedir() .. 'Scripts/IcpBridge/'

local udp
local nextSendAt = 0
local aircraft          -- name of the aircraft we are set up for
local ids = {}          -- indicator ids found for the current aircraft, by signature
local nextScanAt = 0
local aircraftSince = 0
local dumpDone = false
local errorLogged = false
local configStamp, nextConfigAt = nil, 0
local radios = {}       -- radios the ICP can tune in the current aircraft: { name, device id }, COM1 first
local before = {}       -- radio number -> the frequency it had before the ICP last changed it
local lastTuned         -- radio number the ICP changed last
local fuelLog = {}      -- { time, fuel } samples for the fuel time

local function loadConfig(now)
  if now < nextConfigAt then return end
  nextConfigAt = now + 2
  local path = HERE .. 'config.lua'
  local stamp = lfs.attributes(path, 'modification')
  if not stamp or stamp == configStamp then return end
  configStamp = stamp
  local ok, values = pcall(dofile, path)
  if ok and type(values) == 'table' then
    if values.cols == 20 or values.cols == 24 or values.cols == 25 then CFG.cols = values.cols end
    if type(values.dump) == 'boolean' then CFG.dump = values.dump end
  end
end

-- SimAppPro and the DED -----------------------------------------------------------------------
-- SimAppPro draws the F-16's DED on the ICP by asking DCS for cockpit display 6 ("return list_indication(6);").
-- Once the F-16 has been flown it keeps asking in every other aircraft too, gets some other display, and paints
-- an empty DED over ours each time that display changes: the screen flickers and cannot be read.
-- So outside the F-16 that one request gets no answer. Everything else that reads the cockpit is passed through.
local guardLogged = false
if type(IcpBridgeGuard) ~= 'table' and type(list_indication) == 'function'
    and type(debug) == 'table' and type(debug.getinfo) == 'function' then
  IcpBridgeGuard = { real = list_indication, block = true, seen = 0 }
  local guard = IcpBridgeGuard
  -- true when the caller is SimAppPro's request: a "return list_indication(6);" run by its wwtExport.lua.
  -- That request is a tail call, so Lua shows a "tail" marker right above us and wwtExport.lua a little further up.
  local function fromSimAppPro()
    local tail = false
    for level = 2, 10 do
      local info = debug.getinfo(level, 'S')
      if not info then return false end
      if info.what == 'tail' then
        tail = true
      elseif tail and type(info.source) == 'string' and info.source:find('wwtExport', 1, true) then
        return true
      end
    end
    return false
  end
  list_indication = function(id)
    if guard.block and id == 6 then
      local ok, hit = pcall(fromSimAppPro)
      if ok and hit then
        guard.seen = guard.seen + 1
        return nil
      end
    end
    return guard.real(id)
  end
end
local function guardDed(name)
  local guard = IcpBridgeGuard
  if type(guard) ~= 'table' then return end
  guard.block = not (name and name:find('^F%-16C'))
  if name and guard.block and guard.seen > 0 and not guardLogged then
    guardLogged = true
    log.write('ICPBRIDGE', log.INFO, 'SimAppPro asked for the F-16 DED in ' .. name .. '; left unanswered so it does not draw over the ICP')
  end
end

-- helpers --------------------------------------------------------------------------------

local function call(name, ...)
  local f = _G[name]
  if type(f) ~= 'function' then return nil end
  local ok, result = pcall(f, ...)
  if ok then return result end
  return nil
end

local function indication(id)
  if type(list_indication) ~= 'function' then return '' end
  local ok, text = pcall(list_indication, id)
  if ok and type(text) == 'string' then return text end
  return ''
end

-- name -> value of one cockpit display
local function parse(id)
  local values = {}
  if not id then return values end
  for name, value in indication(id):gmatch(SEPARATOR .. '([^\n]+)\n([^\n]*)\n') do values[name] = value end
  return values
end

local function clean(text)
  text = tostring(text or '')
  text = text:gsub('[\192-\255][\128-\191]*', '?')
  text = text:gsub('[%z\1-\31\127-\255]', ' ')
  return text
end

local function trim(text)
  return (clean(text):gsub('^%s+', ''):gsub('%s+$', ''))
end

local function digits(text)
  return (tostring(text or ''):gsub('[^%d]', ''))
end

local function round(value)
  return math.floor(value + 0.5)
end

-- looks through the cockpit displays for the ones holding the given element names
local function ensure(signatures, now)
  local missing = false
  for key in pairs(signatures) do
    if not ids[key] or #ids[key] == 0 then missing = true end
  end
  if not missing or now < nextScanAt then return end
  nextScanAt = now + 5
  for key in pairs(signatures) do ids[key] = {} end
  for id = 0, MAX_INDICATOR do
    local text = indication(id)
    if text ~= '' then
      for key, name in pairs(signatures) do
        if text:find('\n' .. name .. '\n', 1, true) then
          local list = ids[key]
          list[#list + 1] = id
        end
      end
    end
  end
end

-- frequency of a radio device in Hz, or nil
local function hertz(device)
  local ok, value = pcall(function()
    local radio = GetDevice(device)
    return radio and radio:get_frequency()
  end)
  if ok and type(value) == 'number' and value > 0 then return value end
  return nil
end

-- frequency of a radio device in MHz, as text
local function frequency(device)
  local value = hertz(device)
  if value then return string.format('%7.3f', value / 1000000) end
  return '---.---'
end

local function number(value)
  if type(value) ~= 'number' then return '--' end
  return string.format('%d', round(value))
end

-- time of day in the mission
local function clock()
  local seconds = (tonumber(call('LoGetMissionStartTime')) or 0) + (tonumber(call('LoGetModelTime')) or 0)
  seconds = math.floor(seconds) % 86400
  return string.format('%02d:%02d:%02d', math.floor(seconds / 3600), math.floor(seconds / 60) % 60, seconds % 60)
end

-- one line of the screen: something at the left end, something at the right end
local function row(left, right)
  local room = CFG.cols - #right
  return string.format('%-' .. room .. 's', left):sub(1, room) .. right
end
-- how long the fuel lasts at the rate it has been dropping over the last two minutes, as hours+minutes
local function fuelTime(fuel)
  fuel = tonumber(fuel)
  local now = tonumber(call('LoGetModelTime'))
  if not fuel or not now then return '-+--' end
  local last = fuelLog[#fuelLog]
  if last and now < last[1] then fuelLog = {}; last = nil end
  if not last or now - last[1] >= 5 then
    fuelLog[#fuelLog + 1] = { now, fuel }
    if #fuelLog > 25 then table.remove(fuelLog, 1) end
  end
  local first = fuelLog[1]
  local span = now - first[1]
  if span < 30 then return '-+--' end
  local rate = (first[2] - fuel) / span          -- per second
  if rate <= 0 then return '-+--' end
  local minutes = math.floor(fuel / rate / 60)
  if minutes > 5999 then return '-+--' end
  return string.format('%d+%02d', math.floor(minutes / 60), minutes % 60)
end

-- fuel and engine speed from the simulator itself, for aircraft whose own gauges cannot be read
-- The simulator gives fuel as a share of a full load (0.60 = 60 %), not as a weight. For the aircraft below the
-- full internal load is known (M_fuel_max in the module's own aircraft definition, in kilograms), so the share
-- becomes pounds, shown to the nearest 10. Any other aircraft shows the percentage.
local FULL_KG = {
  ['C-130J'] = 19692,            -- Mods\aircraft\C130J\Entry\C_130J_30.lua: 43,560 lb
  ['CH-47F'] = 3891.2 * 0.785,   -- CoreMods\aircraft\CH-47F\CH-47F.lua: about 6,730 lb
}
local function simFuel(name)
  local info = call('LoGetEngineInfo')
  if type(info) ~= 'table' then return nil, '--' end
  local total = (tonumber(info.fuel_internal) or 0) + (tonumber(info.fuel_external) or 0)
  if total > 2 then return total, number(total) end      -- already a weight
  if total <= 0 then return nil, '--' end
  for prefix, kg in pairs(FULL_KG) do
    if name and name:sub(1, #prefix) == prefix then
      local pounds = total * kg * 2.20462
      return pounds, string.format('%d', round(pounds / 10) * 10)
    end
  end
  return total * 100, number(total * 100) .. '%'
end

local function simRpm()
  local info = call('LoGetEngineInfo')
  local rpm = type(info) == 'table' and type(info.RPM) == 'table' and info.RPM or {}
  return 'RPM ' .. number(rpm.left) .. ' ' .. number(rpm.right)
end

-- Every screen has the same shape, grouped rather than crowded:
--   radio 1                 clock
--   radio 2                 (the app puts the stopwatch here)
--
--   FUEL amount         TIME left
--   engines
local fuelNow = { '--', '-+--' }      -- the amount and the time left as the main screen shows them, for the fuel page
local function layout(radio1, radio2, fuelAmount, fuelShown, engines)
  local left = fuelTime(fuelAmount)
  fuelNow = { fuelShown, left }
  return {
    row(radio1, clock()),
    radio2,
    '',
    row('FUEL ' .. fuelShown, 'TIME ' .. left),
    engines,
  }
end

-- F/A-18C ----------------------------------------------------------------------------------

local HORNET = { ifei = 'txt_BINGO' }
local function hornet(now)
  ensure(HORNET, now)
  local i = parse(ids.ifei and ids.ifei[1])
  local fuel = digits(i.txt_FUEL_UP)
  local lines = layout('COM1 ' .. frequency(38), 'COM2 ' .. frequency(39), fuel, fuel ~= '' and fuel or '--',
    row('RPM ' .. trim(i.txt_RPM_L) .. ' ' .. trim(i.txt_RPM_R), 'EGT ' .. trim(i.txt_TEMP_L) .. ' ' .. trim(i.txt_TEMP_R)))
  lines.radios = { { 'COM1', 38 }, { 'COM2', 39 } }
  return lines
end

-- AH-64D -----------------------------------------------------------------------------------
-- UHF and VHF as the up-front display (EUFD) shows them for the seat you are in; < marks the radio you talk on.

local APACHE = { eufd = 'Radio_VHF' }
local function apache(now)
  ensure(APACHE, now)
  local seat = 0   -- 0 pilot, 1 CPG
  pcall(function() seat = get_param_handle('SEAT'):get() end)
  local eufds = ids.eufd or {}
  local e = parse((seat == 1) and eufds[2] or eufds[1])
  local function radio(name, device)
    local selected = trim(e['Rts_' .. name .. '_']) ~= '' or trim(e['Rts__' .. name]) ~= ''
    local shown = trim(e['Frequency_' .. name])
    if shown == '' then shown = trim(frequency(device)) end
    return name .. ' ' .. string.format('%7s', shown) .. (selected and ' <' or '')
  end
  local fuel = trim(e.Fuel_)
  local amount, shown = digits(fuel), fuel
  if fuel == '' then amount, shown = simFuel() end
  local lines = layout(radio('UHF', 57), radio('VHF', 58), amount, shown, simRpm())
  lines.radios = { { 'UHF', 57 }, { 'VHF', 58 } }
  return lines
end

-- CH-47F (ARC-164 is device 50, ARC-186 is 51: its devices.lua skips numbers with bare counter() lines)
-- and C-130J: radios straight from the radio sets, fuel and engines from the simulator ----

local function chinook(name)
  local amount, shown = simFuel(name)
  local lines = layout('UHF ' .. frequency(50), 'VHF ' .. frequency(51), amount, shown, simRpm())
  lines.radios = { { 'UHF', 50 }, { 'VHF', 51 } }
  return lines
end

local function hercules(name)
  local amount, shown = simFuel(name)
  local lines = layout('UHF1 ' .. frequency(7), 'VHF1 ' .. frequency(6), amount, shown, simRpm())
  lines.radios = { { 'UHF1', 7, cni = 7 }, { 'VHF1', 6, cni = 9 } }
  return lines
end

local function other(name)
  local amount, shown = simFuel()
  return layout(name, '', amount, shown, simRpm())
end
-- The engine page (a button in the app can call it up for a few seconds): what did not fit on the main screen.
local function enginePage(name)
  local info = call('LoGetEngineInfo')
  if type(info) ~= 'table' then info = {} end
  local function pair(label, values, scale, format)
    values = type(values) == 'table' and values or {}
    local left, right = tonumber(values.left), tonumber(values.right)
    if not left and not right then return label .. ' --' end
    return label .. ' ' .. string.format(format, (left or 0) * scale) .. ' ' .. string.format(format, (right or 0) * scale)
  end
  if name:find('^FA%-18C') then
    local i = parse(ids.ifei and ids.ifei[1])
    return {
      'ENGINES',
      row('RPM ' .. trim(i.txt_RPM_L) .. ' ' .. trim(i.txt_RPM_R), 'EGT ' .. trim(i.txt_TEMP_L) .. ' ' .. trim(i.txt_TEMP_R)),
      row('FF ' .. trim(i.txt_FF_L) .. ' ' .. trim(i.txt_FF_R), 'OIL ' .. trim(i.txt_OilPress_L) .. ' ' .. trim(i.txt_OilPress_R)),
      '',
      'BINGO ' .. trim(i.txt_BINGO),
    }
  end
  return {
    'ENGINES',
    pair('RPM', info.RPM, 1, '%.0f'),
    pair('TEMP', info.Temperature, 1, '%.0f'),
    pair('FUEL FLOW', info.FuelConsumption, 7936.6, '%.0f') .. ' PPH',     -- the simulator gives kilograms a second
    pair('HYD', info.HydraulicPressure, 1, '%.0f'),
  }
end

-- The flight page: what the simulator itself knows about the flight, the same in every aircraft.
local function flightPage()
  local function reading(source, scale, format, step)
    local value = tonumber(call(source))
    if not value then return '--' end
    value = value * scale
    if step then value = round(value / step) * step end
    return string.format(format, value)
  end
  local heading = tonumber(call('LoGetMagneticYaw'))
  local g = call('LoGetAccelerationUnits')
  local aoa = tonumber(call('LoGetAngleOfAttack'))
  return {
    'FLIGHT',
    row('SPD ' .. reading('LoGetIndicatedAirSpeed', 1.94384, '%.0f') .. ' KT',
      'HDG ' .. (heading and string.format('%03d', round(math.deg(heading)) % 360) or '--')),
    row('ALT ' .. reading('LoGetAltitudeAboveSeaLevel', 3.28084, '%.0f', 10),
      'AGL ' .. reading('LoGetAltitudeAboveGroundLevel', 3.28084, '%.0f', 10)),
    'CLIMB ' .. reading('LoGetVerticalVelocity', 196.85, '%+.0f', 10) .. ' FPM',
    row('G ' .. (type(g) == 'table' and tonumber(g.y) and string.format('%.1f', g.y) or '--'),
      'AOA ' .. (aoa and string.format('%.1f', math.deg(aoa)) or '--')),
  }
end

-- The fuel page: the amount and time left of the main screen, with the flow and the internal / external split.
local function fuelPage(name)
  local info = call('LoGetEngineInfo')
  if type(info) ~= 'table' then info = {} end
  local flow = '--'
  if name:find('^FA%-18C') then
    local i = parse(ids.ifei and ids.ifei[1])
    local left, right = tonumber(trim(i.txt_FF_L)), tonumber(trim(i.txt_FF_R))      -- the IFEI shows hundreds of pounds an hour
    if left or right then flow = string.format('%d', ((left or 0) + (right or 0)) * 100) end
  elseif type(info.FuelConsumption) == 'table' then
    local left, right = tonumber(info.FuelConsumption.left), tonumber(info.FuelConsumption.right)
    if left or right then flow = string.format('%d', round(((left or 0) + (right or 0)) * 7936.6 / 10) * 10) end
  end
  local weights = (tonumber(info.fuel_internal) or 0) > 2 or (tonumber(info.fuel_external) or 0) > 2      -- some aircraft give weights, most a share of full
  local function share(value)
    value = tonumber(value)
    if not value then return '--' end
    if weights then return string.format('%d', value) end
    return string.format('%d%%', round(value * 100))
  end
  return {
    'FUEL',
    'TOTAL ' .. fuelNow[1],
    'TIME LEFT ' .. fuelNow[2],
    'FLOW ' .. flow .. ' PPH',
    row('INT ' .. share(info.fuel_internal), 'EXT ' .. share(info.fuel_external)),
  }
end

-- The warnings page: what the AH-64D's up-front display lists, warnings first, then cautions, then advisories.
local function warningPage(name)
  if not name:find('^AH%-64D') then return { 'WARNINGS', '', 'ONLY THE AH-64 HAS A', 'LIST THAT CAN BE READ' } end
  local seat = 0
  pcall(function() seat = get_param_handle('SEAT'):get() end)
  local eufds = ids.eufd or {}
  local e = parse((seat == 1) and eufds[2] or eufds[1])
  local lines = { 'WARNINGS' }
  for _, kind in ipairs{ 'WarningList_', 'CautionList_', 'AdvisoryList_' } do
    for index = 1, 6 do
      local entry = trim(e[kind .. index])
      if entry ~= '' and #lines < 5 then lines[#lines + 1] = entry end
    end
  end
  if #lines == 1 then lines[3] = 'NONE'; lines[2] = '' end
  return lines
end

-- What the radar warning receiver says, as DCS hands it out: "launch" when a radar is guiding a missile,
-- "lock" when one is locked on, nil otherwise. Heat-seeking missiles give no radar signal and are not seen here.
local threatLogged = false
local function threat()
  local info = call('LoGetTWSInfo')
  if type(info) ~= 'table' or type(info.Emitters) ~= 'table' then return nil end
  local worst
  for _, emitter in pairs(info.Emitters) do
    local kind = type(emitter) == 'table' and emitter.SignalType
    if kind == 'missile_radiation' then worst = 'launch'
    elseif kind == 'lock' and not worst then worst = 'lock' end
    if (kind == 'missile_radiation' or kind == 'lock') and not threatLogged then
      -- once a mission: what an emitter looks like, to learn from
      threatLogged = true
      local parts = {}
      for key, value in pairs(emitter) do parts[#parts + 1] = tostring(key) .. '=' .. tostring(value) end
      log.write('ICPBRIDGE', log.INFO, 'first threat seen: ' .. table.concat(parts, ' '))
    end
  end
  return worst
end

local function screen(name, now)
  if name:find('^F%-16C') then return nil end        -- SimAppPro draws the real DED
  if name:find('^FA%-18C') then return hornet(now) end
  if name:find('^AH%-64D') then return apache(now) end
  if name:find('^CH%-47F') then return chinook(name) end
  if name:find('^C%-130J') then return hercules(name) end
  return other(name)
end

-- how far true north lies from magnetic north where the aircraft is, in degrees (east positive), or nil.
-- Worked out from the aircraft's own true and magnetic headings.
local function variation(own)
  local magnetic = tonumber(call('LoGetMagneticYaw'))
  local heading = type(own) == 'table' and tonumber(own.Heading)
  if not magnetic or not heading then return nil end
  local value = math.deg(heading - magnetic)
  while value > 180 do value = value - 360 end
  while value < -180 do value = value + 360 end
  return value
end

-- the weather where the aircraft is, for the WX button
local function weather(declination)
  local lines = { 'WEATHER', '' }
  local wind = call('LoGetVectorWindVelocity')
  if type(wind) == 'table' and tonumber(wind.x) and tonumber(wind.z) then
    local knots = math.sqrt(wind.x * wind.x + wind.z * wind.z) * 1.94384
    if knots < 0.5 then
      lines[#lines + 1] = 'WIND CALM'
    else
      -- the vector points where the air is going; wind is named by where it comes from
      local from = round(math.deg(math.atan2(wind.z, wind.x)) + 180 - (declination or 0)) % 360
      if from == 0 then from = 360 end
      lines[#lines + 1] = string.format('WIND %03d/%d KT %s', from, round(knots), declination and 'MAG' or 'TRUE')
    end
  else
    lines[#lines + 1] = 'WIND --'
  end
  local pressure = tonumber(call('LoGetBasicAtmospherePressure'))    -- millimetres of mercury
  if pressure and pressure > 0 then
    lines[#lines + 1] = string.format('QNH %.2f IN  %d HPA', pressure / 25.4, round(pressure * 1.33322))
  end
  return lines
end

-- dump: what the cockpit offers, for working out a screen ---------------------------------------

local function dump(name)
  local path = lfs.writedir() .. 'Logs/IcpBridge-dump-' .. (name:gsub('[^%w%-_]', '_')) .. '.txt'
  local file = io.open(path, 'w')
  if not file then return end
  file:write('ICP Bridge dump for ' .. name .. '\n\n===== radio devices (GetDevice(id):get_frequency) =====\n')
  for id = 1, 120 do
    local ok, value = pcall(function() local d = GetDevice(id); return d and d.get_frequency and d:get_frequency() end)
    if ok and type(value) == 'number' then
      file:write(id .. ' = ' .. value)
      pcall(function()      -- what else the radio can be asked to do
        local names = {}
        for key in pairs(getmetatable(GetDevice(id)).__index) do names[#names + 1] = tostring(key) end
        table.sort(names)
        file:write('   [' .. table.concat(names, ' ') .. ']')
      end)
      file:write('\n')
    end
  end
  local function write(prefix, value)
    if type(value) == 'table' then
      for key, inner in pairs(value) do write(prefix .. '.' .. tostring(key), inner) end
    else
      file:write(prefix .. ' = ' .. tostring(value) .. '\n')
    end
  end
  file:write('\n===== LoGetEngineInfo =====\n')
  write('info', call('LoGetEngineInfo'))
  file:write('\n===== weather, time, position =====\n')
  write('LoGetVectorWindVelocity', call('LoGetVectorWindVelocity'))
  write('LoGetBasicAtmospherePressure', call('LoGetBasicAtmospherePressure'))
  write('LoGetMissionStartTime', call('LoGetMissionStartTime'))
  write('LoGetModelTime', call('LoGetModelTime'))
  local own = call('LoGetSelfData')
  write('LoGetSelfData.LatLongAlt', own and own.LatLongAlt)
  write('LoGetSelfData.Heading', own and own.Heading)
  write('LoGetMagneticYaw', call('LoGetMagneticYaw'))
  write('LoGetTWSInfo', call('LoGetTWSInfo') or 'nothing')       -- the radar warning receiver, where DCS hands it out
  for id = 0, MAX_INDICATOR do
    local text = indication(id)
    if text ~= '' then
      file:write('\n===== list_indication(' .. id .. ') =====\n')
      file:write(text:sub(1, 20000))
      file:write('\n')
    end
  end
  file:close()
end

-- main loop -------------------------------------------------------------------------------

local function send(text)
  if not udp then
    udp = socket.udp()
    udp:settimeout(0)
    udp:setpeername(CFG.host, CFG.port)
  end
  udp:send(text)
end

-- C-130J: the radios take their frequency from the CNI. Set directly, the radio changes but the CNI keeps showing
-- and using its own value. So the frequency is typed into the pilot's CNI, the way the crew does it: clear the
-- scratchpad, COMM TUNE, the digits, then the line key to the right of that radio (COMM TUNE INDEX page: U1, U2,
-- V1, V2, H1, H2 from the top; line keys are SELECT 1-6 on the left and 7-12 on the right).
-- Command numbers are from the module's command_defs.lua (P_CNI, counted from 3001).
local HERC_CNI = 25
local HERC_KEY = { clear = 3074, commTune = 3013, zero = 3030, dot = 3040, select = 3000 }
local keyQueue, nextKeyAt = {}, 0

local function typeIntoCni(lineKey, hz)
  local keys = { HERC_KEY.clear, HERC_KEY.commTune }
  for character in string.format('%.3f', hz / 1000000):gmatch('.') do
    keys[#keys + 1] = character == '.' and HERC_KEY.dot or (HERC_KEY.zero + tonumber(character))
  end
  keys[#keys + 1] = HERC_KEY.select + lineKey
  for _, key in ipairs(keys) do
    keyQueue[#keyQueue + 1] = { key, 1 }     -- press
    keyQueue[#keyQueue + 1] = { key, 0 }     -- release
  end
end

-- one key movement at a time, a little apart, so the CNI sees each press
local function pump(now)
  if #keyQueue == 0 or now < nextKeyAt then return end
  local step = table.remove(keyQueue, 1)
  nextKeyAt = now + 0.07
  pcall(function() GetDevice(HERC_CNI):performClickableAction(step[1], step[2]) end)
end

local function setRadio(slot, hz)
  local radio = radios[slot]
  hz = round(hz / 1000) * 1000      -- radios report a few hertz off; do not carry that along
  if radio.cni then
    typeIntoCni(radio.cni, hz)
    log.write('ICPBRIDGE', log.INFO, 'tune ' .. radio[1] .. ' to ' .. hz .. ' Hz: typing it into the CNI')
    return
  end
  local ok, err = pcall(function() GetDevice(radio[2]):set_frequency(hz) end)
  log.write('ICPBRIDGE', ok and log.INFO or log.ERROR,
    'tune ' .. radio[1] .. ' (device ' .. radio[2] .. ') to ' .. hz .. ' Hz: ' .. (ok and 'sent' or tostring(err)))
end

-- A cockpit control, worked the way a DCS binding would work it: a command with its value goes to the cockpit
-- device it belongs to (device 0 = a general simulator command).
local controlErrors = 0
local function operate(device, command, value)
  local ok, err = pcall(function()
    if device > 0 then GetDevice(device):SetCommand(command, value) else LoSetCommand(command, value) end
  end)
  if not ok and controlErrors < 5 then
    controlErrors = controlErrors + 1
    log.write('ICPBRIDGE', log.ERROR, 'control ' .. command .. ' on device ' .. device .. ': ' .. tostring(err))
  end
end

-- the app asks: "ctl <device> <command> <value>" works a cockpit control,
-- "tune <radio number> <kHz>" sets a radio, "swap" gives the last one set its old frequency back,
-- "back <radio number>" does the same for one named radio
local function listen()
  if not udp then return end
  for _ = 1, 5 do
    local text = udp:receive()
    if not text then return end
    local slot, khz = text:match('^tune (%d+) (%d+)$')
    slot = tonumber(slot)
    if slot and radios[slot] then
      before[slot] = hertz(radios[slot][2]) or before[slot]
      lastTuned = slot
      setRadio(slot, tonumber(khz) * 1000)
    elseif text == 'swap' and lastTuned and radios[lastTuned] and before[lastTuned] then
      local now = hertz(radios[lastTuned][2])
      setRadio(lastTuned, before[lastTuned])
      before[lastTuned] = now or before[lastTuned]
    else
      -- "back <radio number>": that radio returns to the frequency it had before the app last changed it
      local which = tonumber(text:match('^back (%d+)$'))
      if which and radios[which] and before[which] then
        local now = hertz(radios[which][2])
        setRadio(which, before[which])
        before[which] = now or before[which]
        lastTuned = which
      end
      local device, command, value = text:match('^ctl (%d+) (%d+) (%S+)$')
      if command and tonumber(value) then operate(tonumber(device), tonumber(command), tonumber(value)) end
    end
  end
end

local function tick()
  local now = socket.gettime()
  pcall(listen)
  pcall(pump, now)
  if now < nextSendAt then return end
  nextSendAt = now + CFG.interval
  pcall(loadConfig, now)

  local own = call('LoGetSelfData')
  local name = own and own.Name
  guardDed(name)
  if not name then
    aircraft = nil
    send('icpbridge 2\nidle')
    return
  end
  if name ~= aircraft then
    aircraft = name
    ids = {}
    nextScanAt = 0
    aircraftSince = now
    dumpDone = false
    radios = {}
    before = {}
    lastTuned = nil
    fuelLog = {}
    guardLogged = false
    keyQueue = {}
    if type(IcpBridgeGuard) == 'table' then IcpBridgeGuard.seen = 0 end
  end

  if CFG.dump and not dumpDone and now - aircraftSince > 30 then
    dumpDone = true
    pcall(dump, name)
  end

  local lines = screen(name, now)
  radios = lines and lines.radios or {}
  if not lines then
    send('icpbridge 2\naircraft ' .. name .. '\nidle')
    return
  end
  local out = { 'icpbridge 2', 'aircraft ' .. name }
  local found, folder = pcall(lfs.currentdir)       -- where DCS is, so the app can read this aircraft's control list
  if found and type(folder) == 'string' then out[#out + 1] = 'root ' .. folder end
  for slot, radio in ipairs(radios) do out[#out + 1] = 'r ' .. slot .. ' ' .. radio[1] end
  local where = own.LatLongAlt
  if type(where) == 'table' and tonumber(where.Lat) and tonumber(where.Long) then
    out[#out + 1] = string.format('d pos %.6f %.6f %.0f', where.Lat, where.Long, tonumber(where.Alt) or 0)
  end
  local declination = variation(own)
  if declination then out[#out + 1] = string.format('d var %.2f', declination) end
  local ok, wx = pcall(weather, declination)
  if ok then for _, line in ipairs(wx) do out[#out + 1] = 'w ' .. line end end
  local seen, danger = pcall(threat)
  if seen and danger then out[#out + 1] = 't ' .. danger end
  -- the pages a button in the app can call up: "p <page> <line>"
  for _, page in ipairs{ { 'eng', enginePage }, { 'flt', flightPage }, { 'fuel', fuelPage }, { 'caut', warningPage } } do
    local fine, lines = pcall(page[2], name)
    if fine and type(lines) == 'table' then
      for index = 1, 5 do out[#out + 1] = 'p ' .. page[1] .. ' ' .. clean(lines[index] or ''):sub(1, CFG.cols) end
    end
  end
  out[#out + 1] = 'page MAIN'
  for row = 1, 5 do out[#out + 1] = 'l ' .. clean(lines[row] or ''):sub(1, CFG.cols) end
  send(table.concat(out, '\n'))
end

local function safeTick()
  local ok, err = pcall(tick)
  if not ok and not errorLogged then
    errorLogged = true
    log.write('ICPBRIDGE', log.ERROR, tostring(err))
  end
end

-- chain onto whatever export functions are already there ------------------------------------

local upstreamAfterNextFrame = LuaExportAfterNextFrame
local upstreamStop = LuaExportStop

function LuaExportAfterNextFrame()
  if upstreamAfterNextFrame then upstreamAfterNextFrame() end
  safeTick()
end

function LuaExportStop()
  pcall(function()
    send('icpbridge 2\nidle')
    if udp then udp:close() end
    udp = nil
  end)
  aircraft = nil
  if upstreamStop then upstreamStop() end
end

log.write('ICPBRIDGE', log.INFO, 'ICP Bridge export loaded')
