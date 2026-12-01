-- ACGarage Driving HUD (AssettoServer, Driving.Hud).
-- Draws the driver points status bar, toasts, the police stop banner, the ticket card and the radio of police
-- players from the server's online events. The server sends numbers and session IDs only; the texts are made here
-- in the server's language (script configuration: language, slowSide).
-- The script says hello to the server once it can draw; the server then stops writing the same things to the chat.
-- If drawing keeps failing, it tells the server (state 0) and the chat messages come back.

local VERSION = 1

-- Style: every colour and size of the HUD in one place. Sizes are pixels at 1080p, scaled with the screen height.
local function hex(h, a)
  return rgbm(tonumber(h:sub(2, 3), 16) / 255, tonumber(h:sub(4, 5), 16) / 255, tonumber(h:sub(6, 7), 16) / 255, a or 1)
end

local S = {
  -- Surfaces: dark slate panels, thin light border, soft shadow, no glow
  panel = rgbm(20 / 255, 24 / 255, 33 / 255, 0.82),
  panelBorder = rgbm(1, 1, 1, 0.10),
  divider = rgbm(1, 1, 1, 0.12),
  shadow = rgbm(0, 0, 0, 0.09), -- per layer, 3 layers
  barTrack = rgbm(1, 1, 1, 0.10),
  rowSelected = hex('#F2F4F8'),
  segment = rgbm(1, 1, 1, 0.05),
  keyBorder = rgbm(1, 1, 1, 0.28),
  iconBox = rgbm(1, 1, 1, 0.07),
  -- Text
  text = hex('#FFFFFF'),
  label = hex('#A7B0C0'),
  dim = hex('#6B7385'),
  dark = hex('#11141B'), -- on light fills
  darkLabel = hex('#4A5263'),
  pill = hex('#D9DEE7'),
  -- Accents
  gold = hex('#E8C15A'),
  blue = hex('#4DA3FF'),
  green = hex('#3DDC97'),
  red = hex('#E5243B'),
  purple = hex('#8E5BFF'),
  yellow = hex('#F2D40B'),
  -- Fonts (DirectWrite). Japanese text uses fontJa; numbers always fontNum (Segoe UI digits are tabular)
  fontText = 'Segoe UI',
  fontJa = 'Yu Gothic UI',
  fontNum = 'Segoe UI',
  weightValue = 'SemiBold',
  weightTitle = 'SemiBold',
  labelSpacingEn = 0.8, -- extra letter spacing of upper case English labels (px)
  -- Sizes
  margin = 24,
  radius = 9,
  radiusSmall = 4,
  border = 1,
  sizeLabel = 11.5,
  sizeValue = 17,
  sizeSmall = 11,
  sizeBody = 13.5,
  sizeTitle = 24,
  sizeBig = 40,
  sizeTicketFine = 30,
  statusGroupPad = 14,
  statusMinWidths = { 96, 128, 124, 104 },
  statusHeight = 62,
  statusFooter = 30,
  toastWidth = 340,
  toastHeight = 46,
  toastGap = 6,
  toastMax = 4,
  toastLife = 5.5,
  toastTag = 56,
  bannerWidth = 640,
  arrowSize = 92,
  ticketWidth = 330,
  ticketLife = 12,
  radioWidth = 330,
  radioRow = 50,
  frameMaxMeters = 400,
  frameMinSize = 28,
  -- Motion: short ease-out fades and slides, nothing bouncy
  fadeIn = 0.2,
  fadeOut = 0.25,
  slide = 28,
}

-- Configuration from the server (the script's INI section)
local cfg = { language = 'ja', slowSide = 'left' }
if ac.configValues then
  local ok, values = pcall(ac.configValues, { language = 'ja', slowSide = 'left' })
  if ok and type(values) == 'table' then
    cfg.language = values.language == 'en' and 'en' or 'ja'
    cfg.slowSide = values.slowSide == 'right' and 'right' or 'left'
  end
end

-- Texts --------------------------------------------------------------------------------------------------------------

local function fmtInt(n)
  n = math.floor(tonumber(n) or 0)
  local s = tostring(math.abs(n))
  local out = s:reverse():gsub('(%d%d%d)', '%1,'):reverse()
  if out:sub(1, 1) == ',' then out = out:sub(2) end
  return (n < 0 and '−' or '') .. out
end

local function fmtYen(n)
  n = tonumber(n) or 0
  return (n < 0 and '−' or '') .. '¥' .. fmtInt(math.abs(n))
end
local function fmtSigned(n) return (n > 0 and '+' or n < 0 and '−' or '±') .. fmtInt(math.abs(n)) end
local function fmtKm(km) return string.format('%.1f km', math.max(0, km)) end
local function fmtLap(ms)
  ms = math.floor(ms)
  return string.format('%d:%02d.%03d', math.floor(ms / 60000), math.floor(ms / 1000) % 60, ms % 1000)
end

local T = {
  ja = {
    license = { [0] = 'グリーン', [1] = 'ブルー', [2] = 'ゴールド' },
    licenseLabel = '免許', policeLabel = 'パトカー', points = 'ドライバーポイント', money = '所持金', km = '走行距離',
    toBonus = '無事故ボーナスまで', ticketsToday = '今日の取り締まり',
    suspended = function(min) return string.format('パトカーの権限停止中 あと %d 分', min) end,
    aiCar = 'AI 車両', policeCar = 'パトカー', someone = '違反車両',
    streak = function(km) return string.format('無事故 %s km ボーナス', km) end,
    contact = '接触（あなたが当てた側）', contactShared = '接触（双方の責任）', ram = 'パトカーへの接触',
    lapBest = function(t) return '自己ベスト ' .. t end,
    rank = function(r) return r .. '位' end,
    licenseChanged = function(name) return '免許が' .. name .. 'になりました' end,
    policeSuspended = '接触のため、パトカーの権限を停止', suspendedFor = function(min) return min .. ' 分（停止中にまた当てると倍）' end,
    requested = function(n) return n .. ' に停止を求めました' end, requestedSub = '停車を待っています',
    targetStopped = function(n) return n .. ' が停車しました' end, targetStoppedSub = '後ろに停めてください',
    ticketDone = function(n) return n .. ' を取り締まりました' end, noReward = '報酬なし（1日の上限か、同じ相手）',
    policeEscaped = function(n) return n .. ' が逃走しました' end,
    tagPolice = '警察', tagBest = 'BEST', tagLicense = '免許', tagNotice = '!',
    side = { left = '左', right = '右' },
    stopTitle = function(side) return side .. 'に寄せて止まってください' end,
    moveOverTitle = function(side) return '一番' .. side .. 'の車線か路肩に寄せてください' end,
    holdTitle = 'そのまま停車してください',
    waitTitle = 'パトカーを待っています',
    stopSub = function(speed, cap, where, d, car)
      return string.format('測定 %d km/h（上限 %d km/h）・%s %d m に%s', speed, cap, where, d, car)
    end,
    behind = '後方', ahead = '前方', unmarked = '覆面パトカー',
    steps = function(side, hold) return { '一番' .. side .. 'の車線か路肩へ', string.format('停車（%s 秒）', hold), '反則金' } end,
    seconds = '秒', arrow = function(side) return side .. 'へ' end,
    ticketPreview = '交通反則告知（停車したあとに出ます）', ticketFinal = '交通反則告知', escapedHead = '停止の指示に従いませんでした',
    violation = '違反', speeding = '速度超過', escape = '逃走',
    measured = '測定', measuredValue = function(s, cap) return string.format('%d km/h（上限 %d km/h）', s, cap) end,
    fine = '反則金', unchanged = function(name) return name .. '（変わりません）' end,
    radio = '無線', onDuty = function(s) return string.format('勤務中 %d 秒', s) end, onDutyStop = '勤務中', standby = '待機中',
    noTargets = '速度超過の車はいません',
    dirs = { '前方', '右前', '右', '右後ろ', '後方', '左後ろ', '左', '左前' },
    keys = { 'パッシング', 'ホーン', '/stop' },
    hint = function(m) return string.format('前方 %d m 以内の車に停止を求める', m) end,
    ownStop = '停止中', ownRequested = '停車を待っています', ownStopped = '停車しました。後ろに停めてください',
    stopCancelled = '停止の指示は取り消されました', stopCancelledSub = 'パトカーが向かえませんでした。反則はありません',
  },
  en = {
    license = { [0] = 'GREEN', [1] = 'BLUE', [2] = 'GOLD' },
    licenseLabel = 'LICENCE', policeLabel = 'POLICE', points = 'DRIVER POINTS', money = 'MONEY', km = 'DISTANCE',
    toBonus = 'CLEAN BONUS IN', ticketsToday = 'TICKETS TODAY',
    suspended = function(min) return string.format('Police powers suspended: %d min left', min) end,
    aiCar = 'AI car', policeCar = 'Police car', someone = 'The driver',
    streak = function(km) return string.format('%s km clean bonus', km) end,
    contact = 'Contact (you hit them)', contactShared = 'Contact (shared fault)', ram = 'Hitting a police car',
    lapBest = function(t) return 'Personal best ' .. t end,
    rank = function(r) return '#' .. r end,
    licenseChanged = function(name) return 'Licence now ' .. name:lower() end,
    policeSuspended = 'Contact: police powers suspended', suspendedFor = function(min) return min .. ' min (twice as long for another one)' end,
    requested = function(n) return 'You asked ' .. n .. ' to stop' end, requestedSub = 'Waiting for the stop',
    targetStopped = function(n) return n .. ' stopped' end, targetStoppedSub = 'Stop behind the car',
    ticketDone = function(n) return 'Ticket for ' .. n end, noReward = 'No reward (daily cap or same driver)',
    policeEscaped = function(n) return n .. ' escaped' end,
    tagPolice = 'POLICE', tagBest = 'BEST', tagLicense = 'LIC', tagNotice = '!',
    side = { left = 'left', right = 'right' },
    stopTitle = function(side) return 'Pull over to the ' .. side .. ' and stop' end,
    moveOverTitle = function(side) return 'Move to the ' .. side .. 'most lane or the shoulder' end,
    holdTitle = 'Stay stopped',
    waitTitle = 'Wait for the police car',
    stopSub = function(speed, cap, where, d, car)
      return string.format('Measured %d km/h (limit %d km/h) · %s %d m %s', speed, cap, car, d, where)
    end,
    behind = 'behind', ahead = 'ahead', unmarked = 'Unmarked police car',
    steps = function(side, hold) return { side:upper() .. 'MOST LANE OR SHOULDER', string.format('STOP (%s S)', hold), 'FINE' } end,
    seconds = 'SEC', arrow = function(side) return side:upper() end,
    ticketPreview = 'TRAFFIC TICKET (AFTER YOU STOP)', ticketFinal = 'TRAFFIC TICKET', escapedHead = 'YOU DID NOT STOP',
    violation = 'Violation', speeding = 'Speeding', escape = 'Escape',
    measured = 'Measured', measuredValue = function(s, cap) return string.format('%d km/h (limit %d km/h)', s, cap) end,
    fine = 'FINE', unchanged = function(name) return name .. ' (unchanged)' end,
    radio = 'RADIO', onDuty = function(s) return string.format('ON DUTY %ds', s) end, onDutyStop = 'ON DUTY', standby = 'STANDBY',
    noTargets = 'No speeding cars',
    dirs = { 'ahead', 'ahead right', 'right', 'behind right', 'behind', 'behind left', 'left', 'ahead left' },
    keys = { 'FLASH', 'HORN', '/stop' },
    hint = function(m) return string.format('Asks the car ahead within %d m to stop', m) end,
    ownStop = 'STOP', ownRequested = 'Waiting for the stop', ownStopped = 'Stopped. Stop behind it',
    stopCancelled = 'Stop cancelled', stopCancelledSub = 'The police car could not reach you. No ticket',
  }
}

local lang = cfg.language
local function tr() return T[lang] or T.ja end
local function licenseColor(l) return l == 2 and S.gold or l == 1 and S.blue or S.green end

-- State -----------------------------------------------------------------------------------------------------------------

local now = 0
local status, statusAt = nil, -100
local shown = { points = 0, money = 0, bonus = 0, alpha = 0 }
local toasts = {}
local stop, stopAt, stopAlpha = nil, -100, 0
local ticket = nil
local radio, radioAt, radioAlpha = nil, -100, 0
local helloSent, helloTries, broken, failedFrames = -100, 0, false, 0

local function copy(msg, fields)
  local t = {}
  for _, k in ipairs(fields) do t[k] = tonumber(msg[k]) or 0 end
  return t
end

-- Online events (the same layouts as AssettoServer/Server/Driving/DrivingHudPackets.cs) -------------------------------

local helloEvent = ac.OnlineEvent({
  ac.StructItem.key('ACG_DrivingHello'),
  version = ac.StructItem.byte(),
  state = ac.StructItem.byte(),
}, function() end)

local function sayHello(state)
  helloSent = now
  helloTries = helloTries + 1
  pcall(helloEvent, { version = VERSION, state = state })
end

ac.OnlineEvent({
  ac.StructItem.key('ACG_DrivingStatus'),
  money = ac.StructItem.int64(),
  points = ac.StructItem.int32(),
  km = ac.StructItem.float(),
  cleanKm = ac.StructItem.float(),
  bonusKm = ac.StructItem.float(),
  suspended = ac.StructItem.uint16(),
  license = ac.StructItem.byte(),
  flags = ac.StructItem.byte(),
  ticketsToday = ac.StructItem.byte(),
  ticketsLimit = ac.StructItem.byte(),
}, function(sender, msg)
  if sender ~= nil then return end
  local first = status == nil
  status = copy(msg, { 'money', 'points', 'km', 'cleanKm', 'bonusKm', 'suspended', 'license', 'flags', 'ticketsToday', 'ticketsLimit' })
  status.police = status.flags % 2 == 1
  if not ac.configValues then lang = math.floor(status.flags / 2) % 2 == 1 and 'en' or 'ja' end
  statusAt = now
  if first then
    shown.points, shown.money = status.points, status.money
    shown.bonus = status.bonusKm > 0 and status.cleanKm / status.bonusKm or 0
  end
end)

-- Newest on top; the oldest beyond toastMax goes
local function pushToast(t)
  t.born = now
  t.y = nil
  table.insert(toasts, 1, t)
  while #toasts > S.toastMax do table.remove(toasts) end
end

ac.OnlineEvent({
  ac.StructItem.key('ACG_DrivingToast'),
  points = ac.StructItem.int32(),
  money = ac.StructItem.int32(),
  value = ac.StructItem.int32(),
  speed = ac.StructItem.uint16(),
  rank = ac.StructItem.uint16(),
  kind = ac.StructItem.byte(),
  license = ac.StructItem.byte(),
  licenseBefore = ac.StructItem.byte(),
  other = ac.StructItem.byte(),
  flags = ac.StructItem.byte(),
}, function(sender, msg)
  if sender ~= nil then return end
  local t = copy(msg, { 'points', 'money', 'value', 'speed', 'rank', 'kind', 'license', 'licenseBefore', 'other', 'flags' })
  if t.kind == 6 or t.kind == 7 then
    -- Ticket or escape: the ticket card (takes the place of the expected one)
    ticket = { final = true, escaped = t.kind == 7, points = t.points, fine = t.money, speed = t.speed, cap = t.value,
      license = t.license, before = t.licenseBefore, born = now, alpha = ticket and ticket.alpha or 0 }
  elseif t.kind > 0 then
    pushToast(t)
  end
end)

ac.OnlineEvent({
  ac.StructItem.key('ACG_PoliceStop'),
  fine = ac.StructItem.int32(),
  speed = ac.StructItem.uint16(),
  cap = ac.StructItem.uint16(),
  distance = ac.StructItem.uint16(),
  timeLeft = ac.StructItem.uint16(),
  timeTotal = ac.StructItem.uint16(),
  ticketPoints = ac.StructItem.uint16(),
  phase = ac.StructItem.byte(),
  flags = ac.StructItem.byte(),
  hold = ac.StructItem.byte(),
  holdTotal = ac.StructItem.byte(),
  license = ac.StructItem.byte(),
  licenseAfter = ac.StructItem.byte(),
}, function(sender, msg)
  if sender ~= nil then return end
  local s = copy(msg, { 'fine', 'speed', 'cap', 'distance', 'timeLeft', 'timeTotal', 'ticketPoints', 'phase', 'flags', 'hold', 'holdTotal',
    'license', 'licenseAfter' })
  if s.phase == 0 then
    -- The stop ended: the banner fades out; the expected ticket goes with it unless the real one comes
    if stop then stop.ended = true end
    return
  end
  local f = s.flags
  s.slowRight = f % 2 == 1
  s.policeAhead = math.floor(f / 2) % 2 == 1
  s.inPlace = math.floor(f / 4) % 2 == 1
  s.moveOver = math.floor(f / 8) % 2 == 1
  s.policePlayer = math.floor(f / 16) % 2 == 1
  stop, stopAt = s, now
  -- The ticket to expect, until the real one comes
  if not (ticket and ticket.final) then
    ticket = { final = false, points = s.ticketPoints, fine = s.fine, speed = s.speed, cap = s.cap, license = s.license, before = s.license,
      after = s.licenseAfter, born = ticket and ticket.born or now, alpha = ticket and ticket.alpha or 0 }
  end
end)

ac.OnlineEvent({
  ac.StructItem.key('ACG_PoliceRadio'),
  duty = ac.StructItem.uint16(),
  requestMeters = ac.StructItem.uint16(),
  kph0 = ac.StructItem.uint16(),
  kph1 = ac.StructItem.uint16(),
  kph2 = ac.StructItem.uint16(),
  kph3 = ac.StructItem.uint16(),
  id0 = ac.StructItem.byte(),
  id1 = ac.StructItem.byte(),
  id2 = ac.StructItem.byte(),
  id3 = ac.StructItem.byte(),
  next = ac.StructItem.byte(),
  stopId = ac.StructItem.byte(),
  stopPhase = ac.StructItem.byte(),
}, function(sender, msg)
  if sender ~= nil then return end
  local r = copy(msg, { 'duty', 'requestMeters', 'kph0', 'kph1', 'kph2', 'kph3', 'id0', 'id1', 'id2', 'id3', 'next', 'stopId', 'stopPhase' })
  r.targets = {}
  for i = 0, 3 do
    local id = r['id' .. i]
    if id ~= 255 then table.insert(r.targets, { id = id, kph = r['kph' .. i], next = r.next == i }) end
  end
  radio, radioAt = r, now
end)

-- Cars by session ID --------------------------------------------------------------------------------------------------

local carBySession, carMapAt = {}, -100

local function carOf(sessionId)
  if sessionId == nil or sessionId == 255 then return nil end
  if now - carMapAt > 2 then
    carMapAt = now
    carBySession = {}
    local sim = ac.getSim()
    for i = 0, (sim and sim.carsCount or 0) - 1 do
      local c = ac.getCar(i)
      if c then carBySession[c.sessionID] = i end
    end
  end
  local index = carBySession[sessionId]
  return index, index and ac.getCar(index)
end

local function nameOf(sessionId)
  local index = carOf(sessionId)
  local name = index and ac.getDriverName and ac.getDriverName(index)
  if name and name ~= '' then return name end
  return tr().someone
end

-- Drawing helpers ------------------------------------------------------------------------------------------------------

local sc = 1
local function px(v) return v * sc end
local function fade(c, a) return rgbm(c.r, c.g, c.b, c.mult * a) end
local function easeOut(t) t = math.min(math.max(t, 0), 1) return 1 - (1 - t) ^ 3 end

local fonts = {}
local function makeFont(name, weight, spacing)
  local key = name .. '|' .. (weight or '') .. '|' .. (spacing or 0)
  if fonts[key] then return fonts[key] end
  local f = name
  if weight then f = f .. ';Weight=' .. weight end
  if spacing and spacing > 0 and ui.DWriteFont and ui.DWriteFont.spacing then
    local ok, built = pcall(function() return tostring(ui.DWriteFont(name):weight(weight or 'Regular'):spacing(0, spacing, 0)) end)
    if ok and built then f = built end
  end
  fonts[key] = f
  return f
end

-- Text font: Japanese gets a Japanese face, English labels a little letter spacing
local function fText(weight) return makeFont(lang == 'ja' and S.fontJa or S.fontText, weight) end
local function fLabel() return lang == 'ja' and makeFont(S.fontJa) or makeFont(S.fontText, 'SemiBold', S.labelSpacingEn) end
local function fNum(weight) return makeFont(S.fontNum, weight or S.weightValue) end

local function measure(str, size, font)
  ui.pushDWriteFont(font)
  local v = ui.measureDWriteText(str, px(size))
  ui.popDWriteFont()
  return v
end

local function text(str, size, pos, color, font)
  ui.pushDWriteFont(font)
  ui.dwriteDrawText(str, px(size), pos, color)
  ui.popDWriteFont()
end

-- Text in a box, aligned (-1 start, 0 centre, 1 end), clipped to the box
local function textIn(str, size, p1, p2, h, v, color, font)
  ui.pushDWriteFont(font)
  ui.dwriteDrawTextClipped(str, px(size), p1, p2, h, v, false, color)
  ui.popDWriteFont()
end

local function panel(p1, p2, a, radius)
  radius = radius or px(S.radius)
  for i = 3, 1, -1 do
    local g = px(i * 2)
    ui.drawRectFilled(vec2(p1.x - g, p1.y - g + px(3)), vec2(p2.x + g, p2.y + g + px(3)), fade(S.shadow, a), radius + g)
  end
  ui.drawRectFilled(p1, p2, fade(S.panel, a), radius)
  ui.drawRect(p1, p2, fade(S.panelBorder, a), radius, ui.CornerFlags.All, px(S.border))
end

-- Filled tag (GT7 event tag): returns its width
local function tag(str, pos, height, fill, color, a, font)
  font = font or fText('Bold')
  local size = height * 0.62 / sc
  local w = measure(str, size, font).x + height * 0.8
  ui.drawRectFilled(pos, vec2(pos.x + w, pos.y + height), fade(fill, a), px(S.radiusSmall))
  textIn(str, size, pos, vec2(pos.x + w, pos.y + height), 0, 0, fade(color, a), font)
  return w
end

-- Outlined badge (GT7 class badge): returns its width
local function badge(str, pos, height, color, a)
  local font = fText('SemiBold')
  local size = height * 0.6 / sc
  local w = measure(str, size, font).x + height * 0.9
  ui.drawRect(pos, vec2(pos.x + w, pos.y + height), fade(color, a), px(S.radiusSmall), ui.CornerFlags.All, px(1.5))
  textIn(str, size, pos, vec2(pos.x + w, pos.y + height), 0, 0, fade(color, a), font)
  return w
end

local function bar(p1, p2, frac, color, a)
  ui.drawRectFilled(p1, p2, fade(S.barTrack, a), (p2.y - p1.y) / 2)
  frac = math.min(math.max(frac, 0), 1)
  if frac > 0.001 then
    ui.drawRectFilled(p1, vec2(p1.x + (p2.x - p1.x) * frac, p2.y), fade(color, a), (p2.y - p1.y) / 2)
  end
end

local function vline(x, y1, y2, a)
  ui.drawLine(vec2(x, y1), vec2(x, y2), fade(S.divider, a), px(1))
end

local function hline(x1, x2, y, color, a)
  ui.drawLine(vec2(x1, y), vec2(x2, y), fade(color or S.divider, a), px(1))
end

local function triangle(a, b, c, color)
  if ui.drawTriangleFilled then
    ui.drawTriangleFilled(a, b, c, color)
  else
    ui.pathLineTo(a)
    ui.pathLineTo(b)
    ui.pathLineTo(c)
    ui.pathFillConvex(color)
  end
end

-- Status bar (top right) -----------------------------------------------------------------------------------------------

local function drawStatus(W, a)
  local t = tr()
  local st = status
  local police = st.police
  local groups = {
    { label = police and t.policeLabel or t.licenseLabel, kind = 'license' },
    { label = t.points, kind = 'points' },
    police and { label = t.ticketsToday, kind = 'value', value = string.format('%d / %d', st.ticketsToday, st.ticketsLimit) }
      or { label = t.money, kind = 'value', value = fmtYen(shown.money) },
    police and { label = t.money, kind = 'value', value = fmtYen(shown.money) } or { label = t.km, kind = 'value', value = fmtKm(st.km) },
  }

  local pad = px(S.statusGroupPad)
  local pillText = fmtInt(math.floor(shown.points + 0.5)) .. ' pt'
  local total = 0
  for i, g in ipairs(groups) do
    local lw = measure(g.label, S.sizeLabel, fLabel()).x
    local vw
    if g.kind == 'license' then
      vw = measure(t.license[st.license] or '', S.sizeValue * 0.8, fText('SemiBold')).x + px(22)
    elseif g.kind == 'points' then
      vw = measure(pillText, S.sizeValue, fNum()).x + px(20)
    else
      vw = measure(g.value, S.sizeValue, fNum()).x
    end
    g.w = math.max(px(S.statusMinWidths[i] or 90), lw, vw) + pad * 2
    total = total + g.w
  end

  local footer = (not police and st.bonusKm > 0) or (police and st.suspended > 0)
  local h = px(S.statusHeight + (footer and S.statusFooter or 0))
  local x2 = W - px(S.margin)
  local x1 = x2 - total
  local y1 = px(S.margin)
  local slideY = (1 - a) * -px(8)
  y1 = y1 + slideY
  panel(vec2(x1, y1), vec2(x2, y1 + h), a)

  local x = x1
  local labelY = y1 + px(10)
  local valueY = y1 + px(28)
  for i, g in ipairs(groups) do
    if i > 1 then vline(x, y1 + px(12), y1 + px(S.statusHeight - 10), a) end
    text(g.label, S.sizeLabel, vec2(x + pad, labelY), fade(S.label, a), fLabel())
    if g.kind == 'license' then
      badge(t.license[st.license] or '', vec2(x + pad, valueY), px(22), licenseColor(st.license), a)
    elseif g.kind == 'points' then
      -- GT7's "PP" pill: light grey, dark text
      local w = measure(pillText, S.sizeValue, fNum()).x + px(20)
      ui.drawRectFilled(vec2(x + pad, valueY), vec2(x + pad + w, valueY + px(22)), fade(S.pill, a), px(11))
      textIn(pillText, S.sizeValue * 0.9, vec2(x + pad, valueY), vec2(x + pad + w, valueY + px(22)), 0, 0, fade(S.dark, a), fNum())
    else
      textIn(g.value, S.sizeValue, vec2(x + pad, valueY), vec2(x + g.w - pad, valueY + px(22)), -1, 0, fade(S.text, a), fNum())
    end
    x = x + g.w
  end

  if footer then
    local fy = y1 + px(S.statusHeight)
    hline(x1 + px(1), x2 - px(1), fy - px(2), S.divider, a)
    if police then
      local min = math.ceil(math.max(0, st.suspended - (now - statusAt)) / 60)
      local w = tag(t.tagPolice, vec2(x1 + pad, fy + px(6)), px(18), S.red, S.text, a)
      textIn(t.suspended(min), S.sizeSmall, vec2(x1 + pad + w + px(8), fy + px(6)), vec2(x2 - pad, fy + px(24)), -1, 0, fade(S.text, a), fText())
    else
      local left = math.max(0, st.bonusKm - st.cleanKm)
      textIn(t.toBonus, S.sizeSmall, vec2(x1 + pad, fy + px(4)), vec2(x2 - pad, fy + px(18)), -1, 0, fade(S.label, a), fLabel())
      textIn(fmtKm(left), S.sizeSmall, vec2(x1 + pad, fy + px(4)), vec2(x2 - pad, fy + px(18)), 1, 0, fade(S.text, a), fNum())
      bar(vec2(x1 + pad, fy + px(21)), vec2(x2 - pad, fy + px(24)), shown.bonus, S.green, a)
    end
  end

  return y1 + h, x1
end

-- Toasts (under the status bar) ----------------------------------------------------------------------------------------

local function contactOther(t, d)
  if math.floor(d.flags / 2) % 2 == 1 then return t.policeCar end
  if d.flags % 2 == 1 then return nameOf(d.other) end
  return t.aiCar
end

-- Tag text, tag fill, tag text colour, title, sub line (tags starting with a sign or a digit use the numeral font)
local function toastContent(d)
  local t = tr()
  local k = d.kind
  if k == 1 then
    return fmtSigned(d.points), S.green, S.dark, t.streak(string.format('%g', d.value / 10)), '+' .. fmtYen(d.money)
  elseif k == 2 then
    local shared = math.floor(d.flags / 4) % 2 == 1
    return fmtSigned(-d.points), S.red, S.text, shared and t.contactShared or t.contact,
      string.format('%s・%d km/h', contactOther(t, d), d.speed)
  elseif k == 3 then
    return fmtSigned(-d.points), S.red, S.text, t.ram, string.format('%d km/h', d.speed)
  elseif k == 4 then
    local car = ac.getCarName and ac.getCarName(0) or ''
    local track = ac.getTrackName and ac.getTrackName() or ''
    local parts = { t.rank(d.rank) }
    if car ~= '' then table.insert(parts, car) end
    if track ~= '' then table.insert(parts, track) end
    return t.tagBest, S.purple, S.text, t.lapBest(fmtLap(d.value)), table.concat(parts, '・')
  elseif k == 5 then
    return t.tagLicense, licenseColor(d.license), S.dark, t.licenseChanged(t.license[d.license] or ''),
      (t.license[d.licenseBefore] or '') .. ' → ' .. (t.license[d.license] or '')
  elseif k == 8 then
    return fmtSigned(-d.points), S.red, S.text, t.policeSuspended, t.suspendedFor(string.format('%g', d.value / 10))
  elseif k == 9 then
    return t.tagPolice, S.red, S.text, t.requested(nameOf(d.other)), t.requestedSub
  elseif k == 10 then
    return t.tagPolice, S.red, S.text, t.targetStopped(nameOf(d.other)), t.targetStoppedSub
  elseif k == 11 then
    if d.points > 0 or d.money > 0 then
      return fmtSigned(d.points), S.green, S.dark, t.ticketDone(nameOf(d.other)), '+' .. fmtYen(d.money)
    end
    return t.tagNotice, S.yellow, S.dark, t.ticketDone(nameOf(d.other)), t.noReward
  elseif k == 12 then
    return t.tagNotice, S.yellow, S.dark, t.policeEscaped(nameOf(d.other)), ''
  elseif k == 13 then
    return t.tagPolice, S.yellow, S.dark, t.stopCancelled, t.stopCancelledSub
  end
  return nil
end

local function drawToasts(W, top)
  local x2 = W - px(S.margin)
  local w = px(S.toastWidth)
  local h = px(S.toastHeight)
  local y = top + px(10)
  local index = 0
  for i = #toasts, 1, -1 do
    local d = toasts[i]
    if now - d.born > S.toastLife + S.fadeOut then table.remove(toasts, i) end
  end
  for _, d in ipairs(toasts) do
    index = index + 1
    if index > S.toastMax then break end
    local age = now - d.born
    local inA = easeOut(age / S.fadeIn)
    local outA = 1 - easeOut((age - S.toastLife) / S.fadeOut)
    local a = math.min(inA, outA)
    local targetY = y + (index - 1) * (h + px(S.toastGap))
    d.y = d.y and d.y + (targetY - d.y) * math.min(1, ui.deltaTime and ui.deltaTime() * 14 or 0.25) or targetY
    local dx = (1 - inA) * px(S.slide) + (1 - outA) * px(S.slide)
    local p1 = vec2(x2 - w + dx, d.y)
    local p2 = vec2(x2 + dx, d.y + h)
    local tagText, fill, tagColor, title, sub = toastContent(d)
    if tagText then
      panel(p1, p2, a)
      local tw = px(S.toastTag)
      local tp1 = vec2(p1.x + px(10), p1.y + px(11))
      ui.drawRectFilled(tp1, vec2(tp1.x + tw, p2.y - px(11)), fade(fill, a), px(S.radiusSmall))
      local numeric = tagText:find('^[%+%d]') or tagText:sub(1, 3) == '−' or tagText:sub(1, 2) == '±'
      local tagFont = numeric and fNum('Bold') or fText('Bold')
      textIn(tagText, S.sizeBody, tp1, vec2(tp1.x + tw, p2.y - px(11)), 0, 0, fade(tagColor, a), tagFont)
      local tx = tp1.x + tw + px(12)
      if sub ~= '' then
        textIn(title, S.sizeBody, vec2(tx, p1.y + px(5)), vec2(p2.x - px(10), p1.y + px(25)), -1, 0, fade(S.text, a), fText(S.weightTitle))
        textIn(sub, S.sizeSmall, vec2(tx, p1.y + px(24)), vec2(p2.x - px(10), p1.y + px(41)), -1, 0, fade(S.label, a), fText())
      else
        textIn(title, S.sizeBody, p1 + vec2(tx - p1.x, 0), vec2(p2.x - px(10), p2.y), -1, 0, fade(S.text, a), fText(S.weightTitle))
      end
    end
  end
end

-- Police stop: banner (top centre) and arrow -----------------------------------------------------------------------------

local function stopTimeLeft(s)
  -- Counts down between the packets
  return math.max(0, s.timeLeft / 10 - (now - stopAt))
end

local function drawArrow(W, H, a, right, label)
  local size = px(S.arrowSize)
  local cx = right and W - px(S.margin * 4) - size / 2 or px(S.margin * 4) + size / 2
  local cy = H * 0.42
  local p1 = vec2(cx - size / 2, cy - size / 2)
  local p2 = vec2(cx + size / 2, cy + size / 2)
  panel(p1, p2, a, px(S.radius + 3))
  local dir = right and 1 or -1
  local nudge = (math.sin(now * 5) * 0.5 + 0.5) * px(5) * dir
  local s = size * 0.2
  ui.pathLineTo(vec2(cx - dir * s * 0.55 + nudge, cy - s))
  ui.pathLineTo(vec2(cx + dir * s * 0.55 + nudge, cy))
  ui.pathLineTo(vec2(cx - dir * s * 0.55 + nudge, cy + s))
  ui.pathStroke(fade(S.text, a), false, px(7))
  textIn(label, S.sizeBody, vec2(p1.x - px(20), p2.y + px(6)), vec2(p2.x + px(20), p2.y + px(28)), 0, 0, fade(S.text, a), fText('SemiBold'))
end

local function drawStop(W, H, a, statusLeft)
  local t = tr()
  local s = stop
  local side = t.side[s.slowRight and 'right' or 'left']
  local left = stopTimeLeft(s)
  local holdSeconds = string.format('%g', s.holdTotal / 10)
  local stepTexts = t.steps(side, holdSeconds)

  local title, step
  if s.phase == 2 then
    title, step = t.waitTitle, 3
  elseif s.inPlace then
    title, step = t.holdTitle, 2
  elseif s.moveOver then
    title, step = t.moveOverTitle(side), 1
  else
    title, step = t.stopTitle(side), 1
  end

  local w = px(S.bannerWidth)
  local h = px(150)
  -- Centred, unless that runs into the status bar (narrow screens)
  local x1 = math.max(px(S.margin), math.min((W - w) / 2, statusLeft - px(12) - w))
  local y1 = px(S.margin) - (1 - a) * px(12)
  panel(vec2(x1, y1), vec2(x1 + w, y1 + h), a)

  -- Seconds left: big numeral
  local secs = math.ceil(left)
  local numColor = (s.phase == 1 and left < 10) and S.red or S.text
  textIn(tostring(secs), S.sizeBig, vec2(x1, y1 + px(14)), vec2(x1 + px(104), y1 + px(68)), 0, 0, fade(numColor, a), fNum('SemiBold'))
  textIn(t.seconds, S.sizeLabel, vec2(x1, y1 + px(66)), vec2(x1 + px(104), y1 + px(82)), 0, 0, fade(S.label, a), fLabel())
  vline(x1 + px(104), y1 + px(16), y1 + px(84), a)

  -- Tag, instruction, details
  local cx = x1 + px(124)
  tag(t.tagPolice, vec2(cx, y1 + px(13)), px(20), S.red, S.text, a)
  textIn(title, S.sizeTitle, vec2(cx, y1 + px(34)), vec2(x1 + w - px(18), y1 + px(66)), -1, 0, fade(S.text, a), fText(S.weightTitle))
  local where = s.policeAhead and t.ahead or t.behind
  local car = s.policePlayer and t.policeCar or t.unmarked
  textIn(t.stopSub(s.speed, s.cap, where, s.distance, car), S.sizeBody, vec2(cx, y1 + px(66)), vec2(x1 + w - px(18), y1 + px(86)), -1, 0,
    fade(S.label, a), fText())

  -- Steps
  local sx = x1 + px(18)
  local sy = y1 + px(100)
  local sw = (w - px(36) - px(12)) / 3
  local sh = px(32)
  for i = 1, 3 do
    local p1 = vec2(sx + (i - 1) * (sw + px(6)), sy)
    local p2 = vec2(p1.x + sw, sy + sh)
    local active = i == step
    local done = i < step
    ui.drawRectFilled(p1, p2, fade(active and S.rowSelected or S.segment, a), px(S.radiusSmall))
    local color = active and S.dark or done and S.green or S.dim
    local label = (done and '✓ ' or (i .. '  ')) .. stepTexts[i]
    textIn(label, S.sizeSmall + 0.5, vec2(p1.x + px(10), p1.y), vec2(p2.x - px(6), p2.y), -1, 0, fade(color, a), fText('SemiBold'))
    if i == 2 and step == 2 and s.holdTotal > 0 then
      bar(vec2(p1.x + px(6), p2.y - px(4)), vec2(p2.x - px(6), p2.y - px(2)), s.hold / s.holdTotal, S.green, a)
    end
  end

  -- Time left: thin bar under the panel
  local frac = s.timeTotal > 0 and left / (s.timeTotal / 10) or 0
  bar(vec2(x1 + px(2), y1 + h + px(5)), vec2(x1 + w - px(2), y1 + h + px(8)), frac, s.phase == 1 and S.red or S.label, a)

  if s.phase == 1 and not s.inPlace then
    drawArrow(W, H, a, s.slowRight, t.arrow(side))
  end
end

-- Ticket card (bottom right) -------------------------------------------------------------------------------------------

local function drawTicket(W, H, a)
  local t = tr()
  local k = ticket
  local rows = {}
  table.insert(rows, { t.violation, k.escaped and t.escape or t.speeding })
  -- The measured speed and the limit the ticket is for
  if not k.escaped then table.insert(rows, { t.measured, t.measuredValue(k.speed, k.cap) }) end
  table.insert(rows, { t.points, fmtSigned(-k.points) .. ' pt' })
  local before, after = k.before, k.final and k.license or k.after
  local licenseText = before ~= after and ((t.license[before] or '') .. ' → ' .. (t.license[after] or '')) or t.unchanged(t.license[after] or '')
  table.insert(rows, { t.licenseLabel, licenseText })

  local w = px(S.ticketWidth)
  local rowH = px(28)
  local h = px(44) + #rows * rowH + px(56)
  local x1 = W - px(S.margin) - w
  local y1 = H - px(S.margin * 2) - h + (1 - a) * px(16)
  panel(vec2(x1, y1), vec2(x1 + w, y1 + h), a)
  ui.drawRectFilled(vec2(x1 + px(S.radius), y1), vec2(x1 + w - px(S.radius), y1 + px(3)), fade(S.red, a))
  local head = k.escaped and t.escapedHead or k.final and t.ticketFinal or t.ticketPreview
  textIn(head, S.sizeBody, vec2(x1 + px(16), y1 + px(12)), vec2(x1 + w - px(16), y1 + px(34)), -1, 0, fade(S.text, a), fText('SemiBold'))
  hline(x1 + px(1), x1 + w - px(1), y1 + px(42), S.divider, a)
  local y = y1 + px(44)
  for _, r in ipairs(rows) do
    textIn(r[1], S.sizeBody - 1, vec2(x1 + px(16), y), vec2(x1 + w - px(16), y + rowH), -1, 0, fade(S.label, a), fText())
    textIn(r[2], S.sizeBody, vec2(x1 + px(16), y), vec2(x1 + w - px(16), y + rowH), 1, 0, fade(S.text, a), fText('SemiBold'))
    y = y + rowH
    hline(x1 + px(16), x1 + w - px(16), y, rgbm(1, 1, 1, 0.07), a)
  end
  textIn(t.fine, S.sizeLabel, vec2(x1 + px(16), y + px(10)), vec2(x1 + w - px(16), y + px(48)), -1, 1, fade(S.label, a), fLabel())
  textIn(fmtYen(k.fine), S.sizeTicketFine, vec2(x1 + px(16), y + px(6)), vec2(x1 + w - px(16), y + px(50)), 1, 0, fade(S.text, a), fNum('SemiBold'))
end

-- Police radio (top left) and the target frame ---------------------------------------------------------------------------

local sideSign = -1 -- car.side points left in AC; checked with the projection when possible

local function relative(c)
  local me = ac.getCar(0)
  if not me or not c then return nil, nil end
  local d = c.position - me.position
  local fwd = d:dot(me.look)
  local right = d:dot(me.side) * sideSign
  local dist = math.sqrt(fwd * fwd + right * right)
  local angle = math.deg((math.atan2 or math.atan)(right, fwd))
  return dist, angle
end

local function dirText(angle)
  local i = math.floor(((angle % 360) + 22.5) / 45) % 8 + 1
  return tr().dirs[i]
end

local function drawRadio(a)
  local t = tr()
  local r = radio
  local w = px(S.radioWidth)
  local x1, y1 = px(S.margin), px(S.margin)
  local suspended = status and status.suspended > 0
  local rows = r and not suspended and #r.targets or 0
  local own = r and r.stopId ~= 255
  local h = px(40) + (own and px(44) or 0) + math.max(rows, 1) * px(S.radioRow) + px(66)
  panel(vec2(x1, y1), vec2(x1 + w, y1 + h), a)

  -- Header: title and duty
  textIn(t.radio, S.sizeBody + 0.5, vec2(x1 + px(16), y1), vec2(x1 + w - px(16), y1 + px(40)), -1, 0, fade(S.text, a), fText('SemiBold'))
  local dutyLeft = r and math.max(0, r.duty - math.floor(now - radioAt)) or 0
  local onDuty = dutyLeft > 0 or own
  local dutyText = dutyLeft > 0 and t.onDuty(dutyLeft) or own and t.onDutyStop or t.standby
  local dutyColor = onDuty and S.green or S.label
  local dw = measure(dutyText, S.sizeSmall, fText('SemiBold')).x
  textIn(dutyText, S.sizeSmall, vec2(x1, y1), vec2(x1 + w - px(16), y1 + px(40)), 1, 0, fade(dutyColor, a), fText('SemiBold'))
  if onDuty and ui.drawCircleFilled then
    ui.drawCircleFilled(vec2(x1 + w - px(16) - dw - px(9), y1 + px(20)), px(3.5), fade(S.green, a), 12)
  end
  hline(x1 + px(1), x1 + w - px(1), y1 + px(40), S.divider, a)
  local y = y1 + px(40)

  if own then
    local tw = tag(t.ownStop, vec2(x1 + px(16), y + px(13)), px(18), S.red, S.text, a)
    local phase = r.stopPhase == 2 and t.ownStopped or t.ownRequested
    textIn(nameOf(r.stopId), S.sizeBody, vec2(x1 + px(16) + tw + px(10), y + px(4)), vec2(x1 + w - px(16), y + px(24)), -1, 0, fade(S.text, a), fText('SemiBold'))
    textIn(phase, S.sizeSmall, vec2(x1 + px(16) + tw + px(10), y + px(23)), vec2(x1 + w - px(16), y + px(40)), -1, 0, fade(S.label, a), fText())
    y = y + px(44)
    hline(x1 + px(1), x1 + w - px(1), y, S.divider, a)
  end

  if suspended then
    local min = math.ceil(math.max(0, status.suspended - (now - statusAt)) / 60)
    textIn(t.suspended(min), S.sizeBody, vec2(x1 + px(16), y), vec2(x1 + w - px(16), y + px(S.radioRow)), -1, 0, fade(S.red, a), fText('SemiBold'))
    y = y + px(S.radioRow)
  elseif rows == 0 then
    textIn(t.noTargets, S.sizeBody, vec2(x1 + px(16), y), vec2(x1 + w - px(16), y + px(S.radioRow)), -1, 0, fade(S.label, a), fText())
    y = y + px(S.radioRow)
  else
    for _, target in ipairs(r.targets) do
      local rh = px(S.radioRow)
      local sel = target.next
      if sel then ui.drawRectFilled(vec2(x1 + px(1), y), vec2(x1 + w - px(1), y + rh), fade(S.rowSelected, a)) end
      local _, c = carOf(target.id)
      local dist, angle = relative(c)
      -- Direction icon
      local ib1 = vec2(x1 + px(14), y + (rh - px(30)) / 2)
      ui.drawRectFilled(ib1, ib1 + vec2(px(30), px(30)), fade(sel and rgbm(0, 0, 0, 0.08) or S.iconBox, a), px(6))
      if angle then
        local ccx, ccy = ib1.x + px(15), ib1.y + px(15)
        local rad = math.rad(angle)
        local cs, sn = math.cos(rad), math.sin(rad)
        local function rot(x, yy) return vec2(ccx + px(x * cs - yy * sn), ccy + px(x * sn + yy * cs)) end
        triangle(rot(0, -7), rot(5.5, 6), rot(-5.5, 6), fade(sel and S.red or S.label, a))
      end
      local nameColor = sel and S.dark or S.text
      local subColor = sel and S.darkLabel or S.label
      textIn(nameOf(target.id), S.sizeBody + 0.5, vec2(x1 + px(56), y + px(6)), vec2(x1 + w - px(84), y + px(27)), -1, 0, fade(nameColor, a), fText('SemiBold'))
      local meta = dist and string.format('%s %d m', dirText(angle), math.floor(dist + 0.5)) or ''
      textIn(meta, S.sizeSmall, vec2(x1 + px(56), y + px(26)), vec2(x1 + w - px(84), y + px(43)), -1, 0, fade(subColor, a), fText())
      textIn(tostring(target.kph), 20, vec2(x1, y + px(4)), vec2(x1 + w - px(16), y + px(30)), 1, 0, fade(S.red, a), fNum('SemiBold'))
      textIn('km/h', S.sizeSmall - 1, vec2(x1, y + px(28)), vec2(x1 + w - px(16), y + px(42)), 1, 0, fade(subColor, a), fNum('Regular'))
      y = y + rh
      hline(x1 + px(1), x1 + w - px(1), y, S.divider, a)
    end
  end

  -- Keys and hint
  local kx = x1 + px(16)
  local ky = y + px(12)
  for _, key in ipairs(t.keys) do
    local f = fText('SemiBold')
    local kw = measure(key, S.sizeSmall, f).x + px(14)
    ui.drawRect(vec2(kx, ky), vec2(kx + kw, ky + px(20)), fade(S.keyBorder, a), px(S.radiusSmall), ui.CornerFlags.All, px(1))
    textIn(key, S.sizeSmall, vec2(kx, ky), vec2(kx + kw, ky + px(20)), 0, 0, fade(S.text, a), f)
    kx = kx + kw + px(6)
  end
  textIn(t.hint(r and r.requestMeters or 120), S.sizeSmall, vec2(x1 + px(16), ky + px(26)), vec2(x1 + w - px(16), ky + px(44)), -1, 0,
    fade(S.label, a), fText())
end

local function boxCorners(c)
  -- aabbSize is missing in older CSP builds: a car of usual size then
  local ok, size = pcall(function() return c.aabbSize end)
  local hw, hh, hl = 0.95, 0.7, 2.3
  if ok and size and size.x > 0.5 then hw, hh, hl = size.x / 2, size.y / 2, size.z / 2 end
  local center = c.position + c.up * hh
  local out = {}
  for _, sx in ipairs({ -1, 1 }) do
    for _, sy in ipairs({ -1, 1 }) do
      for _, sz in ipairs({ -1, 1 }) do
        table.insert(out, center + c.side * (sx * hw) + c.up * (sy * hh) + c.look * (sz * hl))
      end
    end
  end
  return out
end

local function drawTargetFrame(W, H, a)
  if not ui.projectPoint or not radio then return end
  local target
  for _, tg in ipairs(radio.targets) do
    if tg.next then target = tg end
  end
  if not target then return end
  local _, c = carOf(target.id)
  if not c or c.index == 0 then return end
  local camPos = ac.getCameraPosition()
  local camFwd = ac.getCameraForward()
  local dist = (c.position - camPos):length()
  if dist > S.frameMaxMeters then return end
  local minX, minY, maxX, maxY = math.huge, math.huge, -math.huge, -math.huge
  for _, p in ipairs(boxCorners(c)) do
    if (p - camPos):dot(camFwd) < 0.5 then return end
    local q = ui.projectPoint(p)
    minX, minY, maxX, maxY = math.min(minX, q.x), math.min(minY, q.y), math.max(maxX, q.x), math.max(maxY, q.y)
  end
  if maxX < 0 or maxY < 0 or minX > W or minY > H or maxX - minX > W * 0.8 then return end
  -- Far away cars still get a frame that can be seen
  local grow = math.max(0, px(S.frameMinSize) - (maxX - minX)) / 2 + px(4)
  local growY = math.max(0, px(S.frameMinSize * 0.7) - (maxY - minY)) / 2 + px(4)
  local p1, p2 = vec2(minX - grow, minY - growY), vec2(maxX + grow, maxY + growY)
  ui.drawRect(p1, p2, fade(S.red, a), px(6), ui.CornerFlags.All, px(2))
  local me = ac.getCar(0)
  local meters = me and (c.position - me.position):length() or dist
  local label = string.format('%d km/h · %d m', target.kph, math.floor(meters + 0.5))
  local f = fNum('SemiBold')
  local lw = measure(label, S.sizeSmall + 0.5, f).x + px(14)
  local lp = vec2((p1.x + p2.x) / 2 - lw / 2, p2.y + px(5))
  ui.drawRectFilled(lp, lp + vec2(lw, px(20)), fade(S.red, a), px(S.radiusSmall))
  textIn(label, S.sizeSmall + 0.5, lp, lp + vec2(lw, px(20)), 0, 0, fade(S.text, a), f)
end

-- Which way car.side points, from the projection of the own car (when the camera looks along it)
local function calibrateSide()
  if not ui.projectPoint then return end
  local me = ac.getCar(0)
  if not me then return end
  local camFwd = ac.getCameraForward()
  if math.abs(camFwd:dot(me.look)) < 0.9 or (me.position - ac.getCameraPosition()):dot(camFwd) < 2 then return end
  local a = ui.projectPoint(me.position)
  local b = ui.projectPoint(me.position + me.side * 2)
  local dx = (b.x - a.x) * (camFwd:dot(me.look) > 0 and 1 or -1)
  if math.abs(dx) > 2 then sideSign = dx > 0 and 1 or -1 end
end

-- Script -----------------------------------------------------------------------------------------------------------------

local required = { ui.drawRectFilled, ui.drawRect, ui.drawLine, ui.dwriteDrawText, ui.dwriteDrawTextClipped, ui.measureDWriteText,
  ui.pushDWriteFont, ui.popDWriteFont, ui.pathLineTo, ui.pathStroke, ac.getUI }
local supported = true
for i = 1, 11 do
  if required[i] == nil then supported = false end
end

local calibrated = 0

function script.update(dt)
  now = now + (dt or 0)
  if not supported or broken then return end
  -- Hello until the server answers with the status (it only sends it to clients that said hello)
  if status == nil and helloTries < 6 and now - helloSent > 4 then sayHello(1) end

  if status then
    local k = 1 - math.exp(-(dt or 0) * 8)
    shown.points = shown.points + (status.points - shown.points) * k
    shown.money = shown.money + (status.money - shown.money) * k
    if math.abs(shown.money - status.money) < 1 then shown.money = status.money end
    local frac = status.bonusKm > 0 and status.cleanKm / status.bonusKm or 0
    if frac < shown.bonus - 0.5 then shown.bonus = frac end -- the bonus was reached: start again from the left
    shown.bonus = shown.bonus + (frac - shown.bonus) * k
  end
  -- No update for 3 s (the end was missed): the banner goes
  if stop and (now - stopAt > 3) then stop.ended = true end
  if now - calibrated > 1 then
    calibrated = now
    pcall(calibrateSide)
  end
end

local function step(alpha, visible, dt)
  local target = visible and 1 or 0
  local speed = (visible and 1 / S.fadeIn or 1 / S.fadeOut) * dt
  if alpha < target then return math.min(target, alpha + speed) end
  return math.max(target, alpha - speed)
end

local function draw()
  local uiState = ac.getUI()
  local W, H = uiState.windowSize.x, uiState.windowSize.y
  sc = math.min(math.max(H / 1080, 0.7), 2.5)
  local dt = uiState.dt or 0.016

  local sim = ac.getSim()
  if sim and (sim.isReplayActive or sim.isInMainMenu) then return end

  local top, statusLeft = px(S.margin), W
  if status then
    shown.alpha = step(shown.alpha, true, dt)
    top, statusLeft = drawStatus(W, easeOut(shown.alpha))
  end
  drawToasts(W, top)

  stopAlpha = step(stopAlpha, stop ~= nil and not stop.ended, dt)
  if stop and stopAlpha > 0 then drawStop(W, H, easeOut(stopAlpha), statusLeft) end
  if stop and stop.ended and stopAlpha <= 0 then stop = nil end

  if ticket then
    -- The real ticket stays ticketLife seconds; the expected one as long as the stop
    local visible = ticket.final and now - ticket.born < S.ticketLife or not ticket.final and stop ~= nil and not stop.ended
    ticket.alpha = step(ticket.alpha or 0, visible, dt)
    if ticket.alpha > 0 then drawTicket(W, H, easeOut(ticket.alpha)) elseif not visible then ticket = nil end
  end

  radioAlpha = step(radioAlpha, status ~= nil and status.police and radio ~= nil and now - radioAt < 4, dt)
  if radioAlpha > 0 and radio then
    drawRadio(easeOut(radioAlpha))
    -- The frame is extra: if it fails (projection), the rest still draws
    local ok, err = pcall(drawTargetFrame, W, H, easeOut(radioAlpha))
    if not ok and ac.log then ac.log('ACG HUD frame: ' .. tostring(err)) end
  end
end

function script.drawUI()
  if not supported or broken then return end
  local ok, err = pcall(draw)
  if ok then
    failedFrames = 0
    return
  end
  failedFrames = failedFrames + 1
  if ac.log then ac.log('ACG HUD: ' .. tostring(err)) end
  if failedFrames >= 5 then
    -- Can't draw here: back to the chat messages
    broken = true
    sayHello(0)
  end
end

if supported then sayHello(1) end
