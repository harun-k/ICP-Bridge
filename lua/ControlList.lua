-- Prints the control list of one aircraft, as the DCS options screen would show it.
-- ICP Bridge runs this with DCS's own luae.exe, from the DCS folder. It only reads.
--   luae ControlList.lua <folder that holds joystick default.lua, relative to DCS, with a trailing slash>
-- One line per control, tab separated: name, category, device, down, value, up, value, pressed, value ("-" = none)
local folder = arg[1]

local function loadProfile(filename, dir)
  local f, err = loadfile(filename)
  if not f then error(err) end
  local env = {}
  env.folder = dir
  env.filename = filename
  env._ = function(s) return s end
  env.get_sim_plugin_path = function(name) return 'Mods/aircraft/' .. name end
  env.external_profile = function(name, newdir) return loadProfile(name, newdir or dir) end
  env.defaultDeviceAssignmentFor = function() return {} end
  env.MultiEngineDefaultDeviceAssignmentForThrust = function() return {}, {}, {} end
  env.defaultFFB = function() return {} end
  env.join = function(to, from) for _, v in ipairs(from) do to[#to + 1] = v end return to end
  env.ignore_features = function() end
  env.bindKeyboardCommandsToMouse = function() end
  setmetatable(env, { __index = _G })
  env.dofile = function(name)
    local g, e = loadfile(name)
    if not g then error(e) end
    setfenv(g, env)
    return g()
  end
  setfenv(f, env)
  return f()
end

local ok, res = pcall(loadProfile, folder .. 'default.lua', folder)
if not ok or type(res) ~= 'table' then
  print('ERROR ' .. tostring(res))
  return
end

local function text(v)
  if type(v) == 'table' then
    local parts = {}
    for _, part in ipairs(v) do parts[#parts + 1] = tostring(part) end
    v = table.concat(parts, ' / ')
  end
  return (tostring(v or ''):gsub('[\t\r\n|]', ' '))
end
local function number(v) return type(v) == 'number' and tostring(v) or '-' end

local seen = {}
for _, c in ipairs(res.keyCommands or {}) do
  if type(c) == 'table' and (type(c.down) == 'number' or type(c.pressed) == 'number') then
    local name, category = text(c.name), text(c.category)
    local key = name .. '\t' .. category
    if name ~= '' and not seen[key] then
      seen[key] = true
      print(table.concat({ name, category, number(c.cockpit_device_id), number(c.down), number(c.value_down),
        number(c.up), number(c.value_up), number(c.pressed), number(c.value_pressed) }, '\t'))
    end
  end
end
