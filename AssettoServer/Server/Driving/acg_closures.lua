-- ACGarage lane closures (AssettoServer, Driving.Closures.Cones).
-- Draws the cones and the arrow board of the roadworks the server sends (ClosureService): visual only, nothing is
-- added to the physics, the work vehicles themselves are the obstacle. Cones are upright quads turned to the camera
-- (orange with a white band), the board a dark panel with a blinking yellow arrow pointing to the open lane, drawn
-- with render.shaderedQuad in script.draw3D. Its own script: if drawing fails, only the cones are gone, not the HUD.

local VERSION = 1
local MAX_CONES = 12
-- The cones appear one after the other within this time once the vehicles stand (ClosureService.ConesMilliseconds)
local CONES_SECONDS = 3
local POP_SECONDS = 0.25
-- Nothing is drawn farther from the camera than this (m)
local DRAW_METERS = 700
-- Cone: height, half widths at the foot and the top, the white band (m)
local CONE_HEIGHT, CONE_FOOT, CONE_TOP = 0.75, 0.19, 0.03
local BAND_FROM, BAND_TO = 0.3, 0.48
-- Arrow board: bottom edge, height and half width (m)
local BOARD_BOTTOM, BOARD_HEIGHT, BOARD_HALF = 1.0, 1.0, 0.9

local ORANGE = rgbm(1.0, 0.36, 0.05, 1)
local WHITE = rgbm(0.92, 0.92, 0.9, 1)
local DARK = rgbm(0.06, 0.06, 0.07, 1)
local POST = rgbm(0.25, 0.25, 0.27, 1)
local YELLOW = rgbm(1.0, 0.78, 0.1, 1)
local YELLOW_OFF = rgbm(0.22, 0.18, 0.05, 1)

local closures = {}
local now = 0
local helloAt, helloTries = -100, 0
local failures, broken = 0, false

-- Online events (the same layouts as AssettoServer/Server/Driving/ClosureHud.cs) --------------------------------------

local helloEvent = ac.OnlineEvent({
  ac.StructItem.key('ACG_ClosuresHello'),
  version = ac.StructItem.byte(),
}, function() end)

local function v3(v) return vec3(v.x, v.y, v.z) end
local function dot(a, b) return a.x * b.x + a.y * b.y + a.z * b.z end
local function len(a) return math.sqrt(dot(a, a)) end
local function norm(a)
  local l = len(a)
  if l < 1e-6 then return vec3(0, 0, 0) end
  return vec3(a.x / l, a.y / l, a.z / l)
end
local function cross(a, b) return vec3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x) end
local UP = vec3(0, 1, 0)

ac.OnlineEvent({
  ac.StructItem.key('ACG_Closure'),
  cones = ac.StructItem.array(ac.StructItem.vec3(), 12),
  arrow = ac.StructItem.vec3(),
  age = ac.StructItem.uint16(),
  id = ac.StructItem.byte(),
  count = ac.StructItem.byte(),
}, function(sender, msg)
  if sender ~= nil then return end
  if msg.count == 0 then
    closures[msg.id] = nil
    return
  end
  local cones = {}
  -- An FFI array: 0-based
  for i = 0, math.min(msg.count, MAX_CONES) - 1 do cones[#cones + 1] = v3(msg.cones[i]) end
  local arrow = v3(msg.arrow)
  local first, last = cones[1], cones[#cones]
  -- Along the road: from the first cone to the last; towards the open lane: from the board (middle of the lane) to the line of cones
  local forward = norm(vec3(last.x - first.x, 0, last.z - first.z))
  local toLine = last - arrow
  local side = norm(toLine - forward * dot(toLine, forward))
  closures[msg.id] = { cones = cones, arrow = arrow, forward = forward, side = side, at = now - msg.age / 10 }
end)

-- Drawing -----------------------------------------------------------------------------------------------------------

local quad = {
  p1 = vec3(), p2 = vec3(), p3 = vec3(), p4 = vec3(),
  async = true,
  cacheKey = 7301,
  values = { gColor = rgbm(1, 1, 1, 1) },
  shader = [[float4 main(PS_IN pin) { return float4(gColor.rgb, 1); }]],
}

-- A quad from four corners, in both windings: seen from either side whatever the cull mode
local function drawQuad(a, b, c, d, color)
  quad.values.gColor = color
  quad.p1, quad.p2, quad.p3, quad.p4 = a, b, c, d
  render.shaderedQuad(quad)
  quad.p1, quad.p2, quad.p3, quad.p4 = d, c, b, a
  render.shaderedQuad(quad)
end

-- One horizontal slice of a cone turned to the camera: from height h1 to h2 above its foot
local function coneSlice(foot, right, h1, h2, scale, color)
  local w1 = (CONE_FOOT + (CONE_TOP - CONE_FOOT) * h1 / CONE_HEIGHT) * scale
  local w2 = (CONE_FOOT + (CONE_TOP - CONE_FOOT) * h2 / CONE_HEIGHT) * scale
  local y1, y2 = UP * (h1 * scale), UP * (h2 * scale)
  drawQuad(foot + y1 - right * w1, foot + y2 - right * w2, foot + y2 + right * w2, foot + y1 + right * w1, color)
end

local function drawCone(foot, camera, scale)
  local toCamera = camera - foot
  local right = norm(cross(UP, vec3(toCamera.x, 0, toCamera.z)))
  coneSlice(foot, right, 0, BAND_FROM, scale, ORANGE)
  coneSlice(foot, right, BAND_FROM, BAND_TO, scale, WHITE)
  coneSlice(foot, right, BAND_TO, CONE_HEIGHT, scale, ORANGE)
end

-- The board faces the traffic (against forward), the arrow points along side (to the open lane), blinking
local function drawBoard(c)
  local f, s = c.forward, c.side
  local base = c.arrow
  local bottom, top = base + UP * BOARD_BOTTOM, base + UP * (BOARD_BOTTOM + BOARD_HEIGHT)
  drawQuad(base - s * 0.05, bottom - s * 0.05, bottom + s * 0.05, base + s * 0.05, POST)
  drawQuad(bottom - s * BOARD_HALF, top - s * BOARD_HALF, top + s * BOARD_HALF, bottom + s * BOARD_HALF, DARK)

  local color = (now % 1) < 0.6 and YELLOW or YELLOW_OFF
  local front = f * -0.03
  local mid = base + UP * (BOARD_BOTTOM + BOARD_HEIGHT / 2) + front
  local shaft = 0.12
  drawQuad(mid - s * 0.6 - UP * shaft, mid - s * 0.6 + UP * shaft, mid + s * 0.2 + UP * shaft, mid + s * 0.2 - UP * shaft, color)
  -- The head: a triangle (two corners at the tip)
  drawQuad(mid + s * 0.2 - UP * 0.36, mid + s * 0.2 + UP * 0.36, mid + s * 0.68, mid + s * 0.68, color)
end

local function drawClosures()
  local camera = ac.getCameraPosition()
  for _, c in pairs(closures) do
    if len(c.arrow - camera) < DRAW_METERS then
      local age = now - c.at
      local n = #c.cones
      for i, foot in ipairs(c.cones) do
        -- Front to back: the first cone the traffic meets first
        local appear = (i - 1) / math.max(1, n) * CONES_SECONDS
        local t = (age - appear) / POP_SECONDS
        if t > 0 then drawCone(foot, camera, math.min(1, t)) end
      end
      if age > 0 then drawBoard(c) end
    end
  end
end

function script.update(dt)
  now = now + dt
  -- Hello at the start and twice more (a lost message), the server answers with the closures there are
  if helloTries < 3 and now - helloAt > (helloTries == 0 and 0 or helloTries == 1 and 5 or 20) then
    helloAt = now
    helloTries = helloTries + 1
    pcall(helloEvent, { version = VERSION })
  end
end

function script.draw3D()
  if broken or next(closures) == nil then return end
  local ok, err = pcall(drawClosures)
  if not ok then
    failures = failures + 1
    if failures == 1 then ac.log('ACG closures: ' .. tostring(err)) end
    if failures >= 10 then broken = true end
  end
end
