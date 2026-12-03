-- ACGarage Driving HUD (AssettoServer, Driving.Hud).
-- Draws the driver's status, toasts, the police stop card, the ticket and the radio of police players from the
-- server's online events, Gran Turismo-like: one column in a corner of the screen (status, then the police card, then
-- the toasts), nothing over the mirror, the gauges or the road. The server sends numbers, session IDs and the car's
-- class; the texts are made here in the server's language (script configuration: language, slowSide).
-- The player can hide the HUD (a key, Alt+H by default), size it, switch to one line or to toasts only and move it to
-- another corner (CSP's online extras menu, kept with ac.storage). The police stop and the ticket always show.
-- The script says hello to the server once it can draw; the server then stops writing the same things to the chat.
-- If drawing keeps failing, it tells the server (state 0) and the chat messages come back.

local VERSION = 2

-- Style: every colour and size of the HUD in one place. Sizes are pixels at 1080p, scaled with the screen height and
-- the player's size option.
local function hex(h, a)
  return rgbm(tonumber(h:sub(2, 3), 16) / 255, tonumber(h:sub(4, 5), 16) / 255, tonumber(h:sub(6, 7), 16) / 255, a or 1)
end

local S = {
  -- Surfaces: translucent, no border, no glow; the text carries a shadow
  surface = rgbm(11 / 255, 14 / 255, 19 / 255, 0.62),
  surfaceStrong = rgbm(11 / 255, 14 / 255, 19 / 255, 0.84), -- things to act on or to read: police, ticket, toast bodies
  cellDark = rgbm(22 / 255, 27 / 255, 35 / 255, 0.92), -- GT7's position box
  cellBorder = rgbm(1, 1, 1, 0.28),
  cellLight = hex('#E4E7EC'), -- GT7's own row: the next car to stop, the current step
  onLight = hex('#12151B'),
  onLightLabel = hex('#4A5263'),
  hair = rgbm(1, 1, 1, 0.14),
  hairSoft = rgbm(1, 1, 1, 0.08),
  track = rgbm(1, 1, 1, 0.16),
  timeTrack = rgbm(1, 1, 1, 0.10),
  timeFill = rgbm(1, 1, 1, 0.75),
  keyFill = rgbm(11 / 255, 14 / 255, 19 / 255, 0.55),
  shadow = rgbm(0, 0, 0, 0.55),
  -- Text
  text = hex('#FFFFFF'),
  label = hex('#AEB6C4'),
  dim = hex('#788293'),
  soft = hex('#E6E9EE'),
  hint = hex('#D2D7DF'),
  -- Colours mean something: red loss or police, blue gain, purple best, yellow notice
  red = hex('#C8352B'),
  negText = hex('#FF7A6E'),
  warnNum = hex('#FF6A5C'),
  purple = hex('#8E4FB8'),
  blue = hex('#2F93DA'),
  yellow = hex('#E2BD3A'),
  licGreen = hex('#4CB584'),
  licBlue = hex('#4A8FE0'),
  licGold = hex('#D6AE4C'),
  duty = hex('#5CC48E'),
  dutyText = hex('#7FD3A6'),
  -- Fonts (DirectWrite). Japanese text uses fontJa; numbers always fontNum (Segoe UI digits are tabular)
  fontText = 'Segoe UI',
  fontJa = 'Yu Gothic UI',
  fontNum = 'Segoe UI',
  ascent = 1.08, -- the baseline below the top of a line of Segoe UI / Yu Gothic UI, × size
  labelSpacingEn = 0.75, -- letter spacing of upper case English labels (px)
  -- Sizes
  margin = 40,
  column = 540,
  gap = 10,
  radius = 4,
  radiusTag = 3,
  radiusCell = 2,
  sizeLabel = 14,
  sizeLabelEn = 12.5,
  sizeValue = 25,
  sizeUnit = 15,
  sizeBig = 40,
  sizeTitle = 27,
  sizeMin = 13,
  compactHeight = 40,
  toastWidth = 440,
  toastHeight = 58,
  toastCell = 86,
  toastGap = 8,
  toastMax = 3,
  toastDelay = 2, -- gains and notices wait this long while the stop card asks for something
  stopHeight = 304,
  ticketHeight = 330,
  ticketLife = 12,
  edgeWidth = 76,
  edgeHeight = 132,
  edgeTop = 430,
  radioWidth = 360,
  frameMaxMeters = 400,
  frameMinSize = 28,
  -- Motion: short ease-out fades and slides; only the move-over cue keeps moving
  fadeIn = 0.2,
  fadeOut = 0.24,
  cardIn = 0.22,
  slide = 16,
  slideOut = 12,
  relayout = 0.15,
  -- The options window (window units, not scaled with the HUD)
  optWidth = 460,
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
local function fmtCr(n)
  n = tonumber(n) or 0
  return (n < 0 and '−' or '') .. fmtInt(math.abs(n)) .. ' Cr'
end
local function fmtSigned(n) return (n > 0 and '+' or n < 0 and '−' or '±') .. fmtInt(math.abs(n)) end
local function fmt1(km) return string.format('%.1f', math.max(0, km)) end
local function fmtLap(ms)
  ms = math.floor(ms)
  return string.format('%d:%02d.%03d', math.floor(ms / 60000), math.floor(ms / 1000) % 60, ms % 1000)
end

local T = {
  ja = {
    license = { [0] = 'グリーン', [1] = 'ブルー', [2] = 'ゴールド' },
    classLabel = 'クラス', carLabel = '車両', policeBox = '警察', policeMini = '警',
    licenseLabel = '免許', policeLabel = 'パトカー', points = 'ドライバーポイント', money = '所持金', ticketsToday = '今日の取り締まり',
    clean = '無事故', bonusIn = 'ボーナスまで',
    suspended = function(min) return string.format('パトカーの権限停止中 あと %d 分', min) end,
    suspendedShort = function(min) return string.format('停止中 %d 分', min) end,
    aiCar = 'AI 車両', policeCar = 'パトカー', someone = '違反車両',
    streak = function(km) return string.format('無事故ボーナス（%s km）', km) end,
    streakSub = function(km) return string.format('%s km を接触なしで走りました', km) end,
    contact = '接触（あなたが当てた側）', contactShared = '接触（双方の責任）', ram = 'パトカーへの接触', streakReset = '無事故はリセット',
    lapBest = function(t) return '自己ベスト ' .. t end,
    rank = function(r) return r .. ' 位' end,
    licenseChanged = function(name) return '免許が' .. name .. 'になりました' end,
    policeSuspended = '接触のため、パトカーの権限を停止', suspendedFor = function(min) return min .. ' 分（停止中にまた当てると倍）' end,
    requested = function(n) return n .. ' に停止を求めました' end, requestedSub = '停車を待っています',
    targetStopped = function(n) return n .. ' が停車しました' end, targetStoppedSub = '後ろに停めてください',
    ticketDone = function(n) return n .. ' を取り締まりました' end, noReward = '報酬なし（1 日の上限か、同じ相手）',
    policeEscaped = function(n) return n .. ' が逃走しました' end,
    tagPolice = '警察', tagBest = 'BEST', tagLicense = '免許', tagNotice = '!', unit = 'pt', sep = '・',
    side = { left = '左', right = '右' },
    stopHead = '停止の指示', timeLeft = '残り', seconds = '秒',
    stopTitle = function(side) return side .. 'に寄せて止まってください' end,
    moveOverTitle = function(side) return '一番' .. side .. 'の車線か路肩に寄せてください' end,
    holdTitle = 'そのまま停車してください',
    waitTitle = 'パトカーを待っています',
    where = function(where, d, car) return string.format('%s %d m に%s', where, d, car) end,
    behind = '後方', ahead = '前方', unmarked = '覆面パトカー',
    measured = '測定', cap = '上限', afterStop = '停車後の反則',
    steps = function(side, hold) return { side .. '端の車線・路肩へ', '停車 ' .. hold .. ' 秒', '反則金' } end,
    arrow = function(side) return side .. 'へ' end,
    ticketFinal = '交通反則告知', escapedHead = '停止の指示に従いませんでした',
    speeding = '速度超過', escape = '逃走', capNote = function(cap) return string.format('（上限 %d km/h）', cap) end,
    fine = '反則金', unchanged = function(name) return name .. '（変わりません）' end, cleanReset = 'リセット（0.0 km から）',
    radio = '無線', onDuty = function(s) return string.format('勤務中 %d 秒', s) end, onDutyStop = '勤務中', standby = '待機中',
    dutyOn = '勤務中', dutyOff = '待機中', dutySuspended = '停止中',
    noTargets = '速度超過の車はいません', nextTarget = '次に止める',
    dirs = { '前方', '右前', '右', '右後ろ', '後方', '左後ろ', '左', '左前' },
    keys = { 'パッシング', 'ホーン', '/stop' },
    hint = function(m) return string.format('前方 %d m 以内の車に停止を求める', m) end,
    ownStop = '停止中', ownRequested = '停車を待っています', ownStopped = '停車しました。後ろに停めてください',
    stopCancelled = '停止の指示は取り消されました', stopCancelledSub = 'パトカーが向かえませんでした。反則はありません',
    -- Thank-you hazards, lane closures
    courtesy = 'サンキューハザード', courtesyTo = function(n) return n .. ' さんにお礼' end, courtesyToAi = 'AI 車両にお礼',
    thanksFrom = function(n) return n .. ' さんからお礼' end, thanksFromAi = 'AI 車両からお礼', otherDriver = '相手のドライバー',
    closureAhead = function(side) return 'この先 車線規制（' .. side .. '車線）' end,
    closureKinds = { [1] = '故障車', [2] = '工事' }, closureIn = function(kind, m) return kind .. '・' .. m .. ' m 先' end,
    closurePassed = '車線規制を安全に通過', closurePassedSub = function(kph) return kph .. ' km/h 以下・接触なし' end,
    -- Options
    optTitle = 'ACGarage HUD', optTooltip = '表示・サイズ・位置', optDisplay = '表示', optNotice = 'お知らせ',
    optShow = 'HUD を表示', optOn = 'オン', optOff = 'オフ', optKey = '切り替えキー',
    optMode = '表示モード', modes = { full = '標準', compact = '簡略', notify = '通知のみ' },
    optSize = 'サイズ', optCorner = '位置', corners = { tl = '左上', tr = '右上', bl = '左下', br = '右下' },
    optAlways = '停止の指示と反則告知は、HUD を隠していても表示します。',
    optReset = '既定に戻す', optClose = '閉じる',
    help = {
      none = '変更はすぐ反映され、次回も引き継がれます。',
      visible = 'HUD の表示と非表示を切り替えます。キーは押して変えられます。',
      mode = '簡略：1 行だけ。通知のみ：ステータスを隠し、通知だけ出します。',
      size = 'HUD の大きさ（75〜150 %）。',
      corner = '警察の無線（パトカー側）は反対側の上に出ます。',
    },
  },
  en = {
    license = { [0] = 'GREEN', [1] = 'BLUE', [2] = 'GOLD' },
    classLabel = 'CLASS', carLabel = 'CAR', policeBox = 'POLICE', policeMini = 'P',
    licenseLabel = 'LICENCE', policeLabel = 'POLICE CAR', points = 'DRIVER POINTS', money = 'MONEY', ticketsToday = 'TICKETS TODAY',
    clean = 'CLEAN', bonusIn = 'bonus in',
    suspended = function(min) return string.format('Police powers suspended: %d min left', min) end,
    suspendedShort = function(min) return string.format('Suspended %d min', min) end,
    aiCar = 'AI car', policeCar = 'Police car', someone = 'The driver',
    streak = function(km) return string.format('Clean bonus (%s km)', km) end,
    streakSub = function(km) return string.format('%s km without a contact', km) end,
    contact = 'Contact (you hit them)', contactShared = 'Contact (shared fault)', ram = 'Hitting a police car', streakReset = 'clean streak reset',
    lapBest = function(t) return 'Personal best ' .. t end,
    rank = function(r) return '#' .. r end,
    licenseChanged = function(name) return 'Licence now ' .. name:lower() end,
    policeSuspended = 'Contact: police powers suspended', suspendedFor = function(min) return min .. ' min (twice as long for another one)' end,
    requested = function(n) return 'You asked ' .. n .. ' to stop' end, requestedSub = 'Waiting for the stop',
    targetStopped = function(n) return n .. ' stopped' end, targetStoppedSub = 'Stop behind the car',
    ticketDone = function(n) return 'Ticket for ' .. n end, noReward = 'No reward (daily cap or same driver)',
    policeEscaped = function(n) return n .. ' escaped' end,
    tagPolice = 'POLICE', tagBest = 'BEST', tagLicense = 'LIC', tagNotice = '!', unit = 'pt', sep = ' · ',
    side = { left = 'left', right = 'right' },
    stopHead = 'STOP REQUEST', timeLeft = '', seconds = 's',
    stopTitle = function(side) return 'Pull over to the ' .. side .. ' and stop' end,
    moveOverTitle = function(side) return 'Move to the ' .. side .. 'most lane or the shoulder' end,
    holdTitle = 'Stay stopped',
    waitTitle = 'Wait for the police car',
    where = function(where, d, car) return string.format('%s %d m %s', car, d, where) end,
    behind = 'behind', ahead = 'ahead', unmarked = 'Unmarked police car',
    measured = 'MEASURED', cap = 'LIMIT', afterStop = 'TICKET',
    steps = function(side, hold) return { side:sub(1, 1):upper() .. side:sub(2) .. ' lane / shoulder', 'Stop ' .. hold .. ' s', 'Fine' } end,
    arrow = function(side) return side:upper() end,
    ticketFinal = 'TRAFFIC TICKET', escapedHead = 'YOU DID NOT STOP',
    speeding = 'Speeding', escape = 'Escape', capNote = function(cap) return string.format('(limit %d km/h)', cap) end,
    fine = 'Fine', unchanged = function(name) return name .. ' (unchanged)' end, cleanReset = 'Reset (from 0.0 km)',
    radio = 'RADIO', onDuty = function(s) return string.format('ON DUTY %ds', s) end, onDutyStop = 'ON DUTY', standby = 'STANDBY',
    dutyOn = 'On duty', dutyOff = 'Standby', dutySuspended = 'Suspended',
    noTargets = 'No speeding cars', nextTarget = 'next to stop',
    dirs = { 'ahead', 'ahead right', 'right', 'behind right', 'behind', 'behind left', 'left', 'ahead left' },
    keys = { 'FLASH', 'HORN', '/stop' },
    hint = function(m) return string.format('Asks the car ahead within %d m to stop', m) end,
    ownStop = 'STOP', ownRequested = 'Waiting for the stop', ownStopped = 'Stopped. Stop behind it',
    stopCancelled = 'Stop cancelled', stopCancelledSub = 'The police car could not reach you. No ticket',
    courtesy = 'Thank-you hazards', courtesyTo = function(n) return 'To ' .. n end, courtesyToAi = 'To an AI car',
    thanksFrom = function(n) return 'Thanks from ' .. n end, thanksFromAi = 'Thanks from an AI car', otherDriver = 'the other driver',
    closureAhead = function(side) return 'Lane closed ahead (' .. side .. ' lane)' end,
    closureKinds = { [1] = 'Broken-down car', [2] = 'Roadworks' }, closureIn = function(kind, m) return kind .. ' in ' .. m .. ' m' end,
    closurePassed = 'Passed the lane closure safely', closurePassedSub = function(kph) return kph .. ' km/h or less, no contact' end,
    optTitle = 'ACGarage HUD', optTooltip = 'Show, size and corner', optDisplay = 'Display', optNotice = 'Note',
    optShow = 'Show the HUD', optOn = 'On', optOff = 'Off', optKey = 'Key',
    optMode = 'Mode', modes = { full = 'Full', compact = 'Compact', notify = 'Toasts only' },
    optSize = 'Size', optCorner = 'Corner', corners = { tl = 'Top left', tr = 'Top right', bl = 'Bottom left', br = 'Bottom right' },
    optAlways = 'Police stops and tickets show even when the HUD is hidden.',
    optReset = 'Defaults', optClose = 'Close',
    help = {
      none = 'Changes apply at once and are kept for next time.',
      visible = 'Shows or hides the HUD. Click the key to change it.',
      mode = 'Compact: one line. Toasts only: no status, toasts only.',
      size = 'Size of the HUD (75 to 150 %).',
      corner = 'The police radio (police cars) goes to the other top corner.',
    },
  }
}

local lang = cfg.language
local function tr() return T[lang] or T.ja end
local function licenseColor(l) return l == 2 and S.licGold or l == 1 and S.licBlue or S.licGreen end

-- State -----------------------------------------------------------------------------------------------------------------

local now = 0
local status, statusAt = nil, -100
local shown = { points = 0, money = 0, bonus = 0, alpha = 0 }
local toasts = {}
local stop, stopAt, stopAlpha = nil, -100, 0
local ticket = nil
local radio, radioAt, radioAlpha = nil, -100, 0
local hudAlpha = 1
local helloSent, helloTries, broken, failedFrames = -100, 0, false, 0

local function copy(msg, fields)
  local t = {}
  for _, k in ipairs(fields) do t[k] = tonumber(msg[k]) or 0 end
  return t
end

-- HUD options of the player (CSP storage: kept between sessions) ------------------------------------------------------

local OPTION_DEFAULTS = { visible = true, mode = 'full', scale = 1.0, corner = 'tr' }
local MODES = { full = true, compact = true, notify = true }
local CORNERS = { tr = true, tl = true, br = true, bl = true }

-- A stored value as the HUD can use it: anything unexpected falls back to the default
local function cleanOption(key, value)
  if key == 'visible' then
    if type(value) ~= 'boolean' then return OPTION_DEFAULTS.visible end
    return value
  elseif key == 'mode' then
    return MODES[value] and value or OPTION_DEFAULTS.mode
  elseif key == 'corner' then
    return CORNERS[value] and value or OPTION_DEFAULTS.corner
  elseif key == 'scale' then
    value = tonumber(value)
    if not value or value ~= value then return OPTION_DEFAULTS.scale end
    return math.floor(math.min(math.max(value, 0.75), 1.5) * 20 + 0.5) / 20
  end
  return nil
end

local opts = {}
for k, v in pairs(OPTION_DEFAULTS) do opts[k] = v end
local stored = nil
if ac.storage then
  local ok, s = pcall(ac.storage, { visible = true, mode = 'full', scale = 1.0, corner = 'tr' }, 'acgHud')
  if ok and s then
    stored = s
    for k in pairs(OPTION_DEFAULTS) do
      local okGet, v = pcall(function() return s[k] end)
      if okGet then opts[k] = cleanOption(k, v) end
    end
  end
end

local optionsChangedAt = -100
local function setOption(key, value)
  value = cleanOption(key, value)
  if value == nil or opts[key] == value then return end
  opts[key] = value
  if key == 'mode' or key == 'corner' then optionsChangedAt = now end
  if stored then pcall(function() stored[key] = value end) end
end

-- The key showing and hiding the HUD: a control of AC (controls.ini, can be changed in the options), else a fixed Alt+H
local toggleKey, toggleShortcut
do
  local keyH = ui.KeyIndex and ui.KeyIndex.H
  if keyH and ac.ControlButton then
    local ok, b = pcall(ac.ControlButton, 'acgarage/Toggle HUD', { keyboard = { key = keyH, alt = true } })
    if ok and b then toggleKey = b end
  end
  if not toggleKey and keyH and ui.shortcut then
    local ok, s = pcall(ui.shortcut, { key = keyH, alt = true })
    if ok and s then toggleShortcut = s end
  end
end

local function togglePressed()
  local uiState = ac.getUI()
  -- Typing in the chat
  if uiState and uiState.wantCaptureKeyboard then return false end
  local ok, pressed = false, false
  if toggleKey then
    ok, pressed = pcall(function() return toggleKey:pressed() end)
  elseif toggleShortcut then
    ok, pressed = pcall(toggleShortcut)
  end
  return ok and pressed == true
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
  tier = ac.StructItem.string(8),
}, function(sender, msg)
  if sender ~= nil then return end
  local first = status == nil
  status = copy(msg, { 'money', 'points', 'km', 'cleanKm', 'bonusKm', 'suspended', 'license', 'flags', 'ticketsToday', 'ticketsLimit' })
  status.tier = (tostring(msg.tier or ''):gsub('^%s+', ''):gsub('%s+$', ''))
  status.police = status.flags % 2 == 1
  if not ac.configValues then lang = math.floor(status.flags / 2) % 2 == 1 and 'en' or 'ja' end
  statusAt = now
  if first then
    shown.points, shown.money = status.points, status.money
    shown.bonus = status.bonusKm > 0 and status.cleanKm / status.bonusKm or 0
  end
end)

-- How long a toast stays (s), and the losses (red): they go above gains and notices and are dropped last
local TOAST_LIFE = { [1] = 4.5, [2] = 6, [3] = 6, [4] = 5, [5] = 6, [8] = 6, [9] = 4.5, [10] = 4.5, [11] = 4.5, [12] = 4.5, [13] = 6, [14] = 4.5,
  [15] = 4.5, [16] = 6, [17] = 4.5 }
local TOAST_LOSS = { [2] = true, [3] = true, [8] = true }

-- Newest first; beyond toastMax the oldest gain or notice goes, the one just arriving included (a gain never
-- pushes out a loss), else the oldest
local function pushToast(t)
  t.born = now
  -- While the stop card asks for something, gains and notices wait a little (not the stop's own cancellation)
  if not TOAST_LOSS[t.kind] and t.kind ~= 13 and stop and not stop.ended then t.born = now + S.toastDelay end
  t.life = TOAST_LIFE[t.kind] or 5
  t.y = nil
  table.insert(toasts, 1, t)
  while #toasts > S.toastMax do
    local drop = #toasts
    for i = #toasts, 1, -1 do
      if not TOAST_LOSS[toasts[i].kind] then
        drop = i
        break
      end
    end
    table.remove(toasts, drop)
  end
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
    -- Ticket or escape: the ticket card, in the place of the stop card (whichever packet comes first)
    ticket = { escaped = t.kind == 7, points = t.points, fine = t.money, speed = t.speed, cap = t.value, license = t.license,
      before = t.licenseBefore, born = now, alpha = ticket and ticket.alpha or 0 }
    if stop then stop.ended = true end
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
    -- The stop ended: the card fades out (the ticket takes its place if one comes)
    if stop then stop.ended = true end
    return
  end
  local f = s.flags
  s.slowRight = f % 2 == 1
  s.policeAhead = math.floor(f / 2) % 2 == 1
  s.inPlace = math.floor(f / 4) % 2 == 1
  s.moveOver = math.floor(f / 8) % 2 == 1
  s.policePlayer = math.floor(f / 16) % 2 == 1
  -- A new stop: its tag dims once, an old ticket makes room
  local new = not stop or stop.ended
  s.appearedAt = new and now or stop.appearedAt
  if new and ticket then ticket.born = math.min(ticket.born, now - S.ticketLife) end
  stop, stopAt = s, now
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

local function nameOf(sessionId, fallback)
  local index = carOf(sessionId)
  local name = index and ac.getDriverName and ac.getDriverName(index)
  if name and name ~= '' then return name end
  return fallback or tr().someone
end

-- Drawing helpers ------------------------------------------------------------------------------------------------------

local sc = 1 -- screen height and the size option
local scr = 1 -- screen height only (margins)
local shadows = true
local CF = ui.CornerFlags or {}
local function px(v) return v * sc end
local function fade(c, a) return rgbm(c.r, c.g, c.b, c.mult * a) end
local function easeOut(t) t = math.min(math.max(t, 0), 1) return 1 - (1 - t) ^ 3 end
local function easeIn(t) t = math.min(math.max(t, 0), 1) return t * t * t end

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

-- Text font: Japanese gets a Japanese face, English labels upper case with a little letter spacing
local function fText(weight) return makeFont(lang == 'ja' and S.fontJa or S.fontText, weight) end
local function fLabel() return lang == 'ja' and makeFont(S.fontJa, 'Medium') or makeFont(S.fontText, 'SemiBold', S.labelSpacingEn) end
local function fNum(weight) return makeFont(S.fontNum, weight or 'SemiBold') end
local function labelSize() return lang == 'ja' and S.sizeLabel or S.sizeLabelEn end

local function measure(str, size, font)
  ui.pushDWriteFont(font)
  local v = ui.measureDWriteText(str, px(size))
  ui.popDWriteFont()
  return v.x
end

-- Text on a baseline, x at its start (align -1 or nil), centre (0) or end (1). Returns its width
local function textAt(str, size, x, baseline, color, font, align)
  ui.pushDWriteFont(font)
  local w = ui.measureDWriteText(str, px(size)).x
  local x1 = align == 1 and x - w or align == 0 and x - w / 2 or x
  local y1 = baseline - px(size) * S.ascent
  if shadows then ui.dwriteDrawText(str, px(size), vec2(x1, y1 + px(1)), fade(S.shadow, color.mult)) end
  ui.dwriteDrawText(str, px(size), vec2(x1, y1), color)
  ui.popDWriteFont()
  return w
end

-- Text on a baseline cut at maxX (names, long titles)
local function textClip(str, size, x, baseline, maxX, color, font)
  ui.pushDWriteFont(font)
  local y1 = baseline - px(size) * S.ascent
  local y2 = y1 + px(size) * 1.5
  if shadows then ui.dwriteDrawTextClipped(str, px(size), vec2(x, y1 + px(1)), vec2(maxX, y2 + px(1)), -1, -1, false, fade(S.shadow, color.mult)) end
  ui.dwriteDrawTextClipped(str, px(size), vec2(x, y1), vec2(maxX, y2), -1, -1, false, color)
  ui.popDWriteFont()
end

-- The size that fits the text in a width (not below the smallest size)
local function fitSize(str, size, font, width)
  local w = measure(str, size, font)
  if w <= px(width) then return size end
  return math.max(S.sizeMin, size * px(width) / w)
end

local function rect(x1, y1, x2, y2, color, radius, flags)
  if x2 - x1 < 0.5 or y2 - y1 < 0.5 then return end
  ui.drawRectFilled(vec2(x1, y1), vec2(x2, y2), color, radius or 0, flags)
end

local function frame(x1, y1, x2, y2, color, radius, thickness)
  ui.drawRect(vec2(x1, y1), vec2(x2, y2), color, radius or 0, CF.All, thickness or px(1))
end

local function hline(x1, x2, y, color, a) rect(x1, y, x2, y + math.max(1, px(1)), fade(color or S.hair, a)) end
local function vline(x, y1, y2, color, a) rect(x, y1, x + math.max(1, px(1)), y2, fade(color or S.hair, a)) end

local function circle(cx, cy, r, color)
  ui.drawRectFilled(vec2(cx - r, cy - r), vec2(cx + r, cy + r), color, r)
end

local function bar(x1, y1, x2, y2, frac, color, track, a)
  local r = (y2 - y1) / 2
  rect(x1, y1, x2, y2, fade(track or S.track, a), r)
  frac = math.min(math.max(frac, 0), 1)
  if frac > 0.001 then rect(x1, y1, x1 + (x2 - x1) * frac, y2, fade(color, a), r) end
end

-- Filled tag (GT7's FINAL LAP / BEST): returns its width
local function tag(str, x, y, h, fill, color, a, size, font)
  size = size or 13
  font = font or fText('Bold')
  local w = measure(str, size, font) + px(size < 15 and 16 or 20)
  rect(x, y, x + w, y + h, fade(fill, a), px(S.radiusTag))
  textAt(str, size, x + w / 2, y + h / 2 + px(size) * 0.36, fade(color, a), font, 0)
  return w
end

-- Outlined licence badge (GT7's class badge): returns its width. align 1: x is its end
local function badge(str, x, y, h, color, a, size, align)
  size = size or 15
  local font = fText('SemiBold')
  local w = measure(str, size, font) + px(size >= 15 and 20 or 16)
  if align == 1 then x = x - w end
  frame(x, y, x + w, y + h, fade(color, a), px(S.radiusTag), px(1.5))
  textAt(str, size, x + w / 2, y + h / 2 + px(size) * 0.36, fade(color, a), font, 0)
  return w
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

local function polyline(points, color, thickness)
  for _, p in ipairs(points) do ui.pathLineTo(p) end
  ui.pathStroke(color, false, thickness)
end

local function step(alpha, visible, dt, inTime, outTime)
  local target = visible and 1 or 0
  local speed = (visible and 1 / (inTime or S.fadeIn) or 1 / (outTime or S.fadeOut)) * dt
  if alpha < target then return math.min(target, alpha + speed) end
  return math.max(target, alpha - speed)
end

local function minutesLeft(seconds, at) return math.ceil(math.max(0, seconds - (now - at)) / 60) end

-- Status (top of the column) -------------------------------------------------------------------------------------------

local function dutyState(t)
  if status.suspended > 0 then return t.dutySuspended, S.red end
  local dutyLeft = radio and now - radioAt < 4 and math.max(0, radio.duty - math.floor(now - radioAt)) or 0
  if dutyLeft > 0 or radio and now - radioAt < 4 and radio.stopId ~= 255 then return t.dutyOn, S.duty end
  return t.dutyOff, S.dim
end

local function statusFoot(st)
  if st.police then return st.suspended > 0 and 'suspended' or nil end
  return st.bonusKm > 0 and 'clean' or nil
end

local function statusHeight()
  return px(statusFoot(status) and 132 or 90)
end

-- A group's value: draws it at x (unless dry) and returns its width
local function groupValue(g, x, y1, a, dry)
  local base = y1 + px(66)
  if g.kind == 'license' then
    local font = fText('SemiBold')
    local w = measure(g.value, 15, font) + px(20)
    if not dry then badge(g.value, x, y1 + px(43), px(26), licenseColor(g.license), a) end
    return w
  elseif g.kind == 'duty' then
    local font = fText('SemiBold')
    local w = px(17) + measure(g.value, 19, font)
    if not dry then
      circle(x + px(4.5), y1 + px(57), px(4.5), fade(g.color, a))
      textAt(g.value, 19, x + px(17), base - px(2), fade(S.text, a), font)
    end
    return w
  end
  local vf = fNum('SemiBold')
  local w = measure(g.value, S.sizeValue, vf)
  local uw = g.unit and px(4) + measure(g.unit, S.sizeUnit, fNum('Medium')) or 0
  if not dry then
    textAt(g.value, S.sizeValue, x, base, fade(S.text, a), vf)
    if g.unit then textAt(g.unit, S.sizeUnit, x + w + px(4), base, fade(S.label, a), fNum('Medium')) end
  end
  return w + uw
end

local function drawStatus(x1, y1, w, a)
  local t = tr()
  local st = status
  local h = statusHeight()
  rect(x1, y1, x1 + w, y1 + h, fade(S.surface, a), px(S.radius))
  local ls = labelSize()

  -- Class box (GT7's position box): the class of the car, or a police car
  local boxLabel, boxValue, boxSize, boxFont = nil, nil, 30, fNum('SemiBold')
  if st.police then
    boxLabel, boxValue, boxSize, boxFont = t.carLabel, t.policeBox, 19, fText('Bold')
  elseif st.tier ~= '' then
    boxLabel, boxValue = t.classLabel, st.tier
  end
  local x = x1
  if boxValue then
    local bx = x1 + px(14)
    rect(bx, y1 + px(14), bx + px(64), y1 + px(78), fade(S.cellDark, a), px(S.radiusCell))
    frame(bx, y1 + px(14), bx + px(64), y1 + px(78), fade(S.cellBorder, a), px(S.radiusCell))
    textAt(boxLabel, 12.5, bx + px(32), y1 + px(34), fade(S.label, a), fLabel(), 0)
    local size = fitSize(boxValue, boxSize, boxFont, 56)
    textAt(boxValue, size, bx + px(32), y1 + px(st.police and 62 or 66), fade(S.text, a), boxFont, 0)
    x = bx + px(64)
  end

  -- Label over value groups, a thin line between them
  local groups
  if st.police then
    local dutyText, dutyColor = dutyState(t)
    groups = {
      { label = t.policeLabel, kind = 'duty', value = dutyText, color = dutyColor },
      { label = t.ticketsToday, value = tostring(st.ticketsToday), unit = '/ ' .. st.ticketsLimit },
      { label = t.money, value = fmtYen(shown.money) },
    }
  else
    groups = {
      { label = t.points, value = fmtInt(math.floor(shown.points + 0.5)), unit = t.unit },
      { label = t.money, value = fmtYen(shown.money) },
      { label = t.licenseLabel, kind = 'license', value = t.license[st.license] or '', license = st.license },
    }
  end
  for i, g in ipairs(groups) do
    local gx = x + px(20)
    if i > 1 then vline(x, y1 + px(24), y1 + px(69), S.hair, a) end
    local lw = textAt(g.label, ls, gx, y1 + px(37), fade(S.label, a), fLabel())
    local vw = groupValue(g, gx, y1, a)
    x = gx + math.max(lw, vw) + px(20)
  end

  local foot = statusFoot(st)
  if foot then
    local fx, fr = x1 + px(20), x1 + w - px(20)
    hline(x1 + px(14), fr, y1 + px(90), S.hair, a)
    local base = y1 + px(115)
    if foot == 'suspended' then
      local tw = tag(t.tagPolice, fx, y1 + px(99), px(22), S.red, S.text, a)
      textAt(t.suspended(minutesLeft(st.suspended, statusAt)), 15, fx + tw + px(10), base, fade(S.text, a), fText('SemiBold'))
    else
      -- Clean streak: done / to do ━━━━░░ bonus in N km
      fx = fx + textAt(t.clean, ls, fx, base, fade(S.label, a), fLabel()) + px(12)
      fx = fx + textAt(fmt1(st.cleanKm), 15, fx, base, fade(S.text, a), fNum('SemiBold')) + px(4)
      fx = fx + textAt('/ ' .. fmt1(st.bonusKm) .. ' km', 13.5, fx, base, fade(S.label, a), fNum('Medium')) + px(12)
      local left = fmt1(st.bonusKm - st.cleanKm)
      fr = fr - textAt(' km', 14, fr, base, fade(S.label, a), fNum('Medium'), 1)
      fr = fr - textAt(left, 14, fr, base, fade(S.text, a), fNum('SemiBold'), 1) - px(4)
      fr = fr - textAt(t.bonusIn, 14, fr, base, fade(S.label, a), lang == 'ja' and fLabel() or fText('Medium'), 1) - px(12)
      if fr - fx > px(24) then bar(fx, y1 + px(108), fr, y1 + px(112), shown.bonus, S.blue, S.track, a) end
    end
  end
end

-- Compact status: one line of 40 px. Returns its width (dry: measures only)
local function drawCompact(x1, y1, a, dry)
  local t = tr()
  local st = status
  local center = y1 + px(20)
  local function base(size) return center + px(size) * 0.36 end
  local x = x1 + px(7)
  local mini = st.police and t.policeMini or st.tier ~= '' and st.tier or nil
  if mini then
    if not dry then
      rect(x, y1 + px(7), x + px(26), y1 + px(33), fade(S.cellDark, a), px(S.radiusCell))
      frame(x, y1 + px(7), x + px(26), y1 + px(33), fade(S.cellBorder, a), px(S.radiusCell))
      local font = st.police and fText('Bold') or fNum('SemiBold')
      textAt(mini, fitSize(mini, 16, font, 22), x + px(13), base(16), fade(S.text, a), font, 0)
    end
    x = x + px(34)
  else
    x = x1 + px(14)
  end

  local first = true
  local function sep()
    if first then
      first = false
      return
    end
    x = x + px(12)
    if not dry then vline(x, center - px(11), center + px(11), S.hair, a) end
    x = x + px(13)
  end
  local function put(str, size, color, font)
    local w = dry and measure(str, size, font) or textAt(str, size, x, base(size), fade(color, a), font)
    x = x + w
  end
  local function dot(color)
    if not dry then circle(x + px(5), center, px(5), fade(color, a)) end
    x = x + px(18)
  end

  if st.police then
    local dutyText, dutyColor = dutyState(t)
    sep()
    dot(dutyColor)
    put(dutyText, 15, S.text, fText('SemiBold'))
    sep()
    put(tostring(st.ticketsToday), 18, S.text, fNum('SemiBold'))
    x = x + px(3)
    put('/ ' .. st.ticketsLimit, 13.5, S.label, fNum('Medium'))
    sep()
    put(fmtYen(shown.money), 18, S.text, fNum('SemiBold'))
  else
    sep()
    put(fmtInt(math.floor(shown.points + 0.5)), 18, S.text, fNum('SemiBold'))
    x = x + px(3)
    put(t.unit, 13.5, S.label, fNum('Medium'))
    sep()
    put(fmtYen(shown.money), 18, S.text, fNum('SemiBold'))
    sep()
    dot(licenseColor(st.license))
    put(t.license[st.license] or '', 15, S.text, fText('SemiBold'))
    if st.bonusKm > 0 then
      sep()
      put(t.clean, 14, S.label, lang == 'ja' and fLabel() or fText('Medium'))
      x = x + px(8)
      if not dry then bar(x, center - px(2), x + px(56), center + px(2), shown.bonus, S.blue, S.track, a) end
      x = x + px(64)
      put(fmt1(st.bonusKm - st.cleanKm) .. ' km', 14, S.label, fNum('Medium'))
    end
  end
  return x + px(14) - x1
end

local function drawCompactBox(edgeX, right, y1, a)
  local w = drawCompact(0, y1, a, true)
  local x1 = right and edgeX - w or edgeX
  rect(x1, y1, x1 + w, y1 + px(S.compactHeight), fade(S.surface, a), px(S.radius))
  drawCompact(x1, y1, a, false)
end

-- Toasts (under the police card) -----------------------------------------------------------------------------------------

local function contactOther(t, d)
  if math.floor(d.flags / 2) % 2 == 1 then return t.policeCar end
  if d.flags % 2 == 1 then return nameOf(d.other) end
  return t.aiCar
end

-- The figure cell (a number and its unit, or a short word) and the body: fill, cell text colour, number, unit or word,
-- title, sub line, amount on the right
local function toastContent(d)
  local t = tr()
  local k = d.kind
  if k == 1 then
    local km = string.format('%g', d.value / 10)
    return S.blue, S.text, fmtSigned(d.points), t.unit, t.streak(km), t.streakSub(km), '+' .. fmtYen(d.money)
  elseif k == 2 then
    local shared = math.floor(d.flags / 4) % 2 == 1
    return S.red, S.text, fmtSigned(-d.points), t.unit, shared and t.contactShared or t.contact,
      table.concat({ contactOther(t, d), d.speed .. ' km/h', t.streakReset }, t.sep)
  elseif k == 3 then
    return S.red, S.text, fmtSigned(-d.points), t.unit, t.ram, d.speed .. ' km/h' .. t.sep .. t.streakReset
  elseif k == 4 then
    local car = ac.getCarName and ac.getCarName(0) or ''
    local track = ac.getTrackName and ac.getTrackName() or ''
    local parts = { t.rank(d.rank) }
    if car ~= '' then table.insert(parts, car) end
    if track ~= '' then table.insert(parts, track) end
    return S.purple, S.text, nil, t.tagBest, t.lapBest(fmtLap(d.value)), table.concat(parts, t.sep)
  elseif k == 5 then
    return licenseColor(d.license), S.onLight, nil, t.tagLicense, t.licenseChanged(t.license[d.license] or ''),
      (t.license[d.licenseBefore] or '') .. ' → ' .. (t.license[d.license] or '')
  elseif k == 8 then
    return S.red, S.text, fmtSigned(-d.points), t.unit, t.policeSuspended, t.suspendedFor(string.format('%g', d.value / 10))
  elseif k == 9 then
    return S.red, S.text, nil, t.tagPolice, t.requested(nameOf(d.other)), t.requestedSub
  elseif k == 10 then
    return S.red, S.text, nil, t.tagPolice, t.targetStopped(nameOf(d.other)), t.targetStoppedSub
  elseif k == 11 then
    if d.points > 0 or d.money > 0 then
      return S.blue, S.text, fmtSigned(d.points), t.unit, t.ticketDone(nameOf(d.other)), '', '+' .. fmtYen(d.money)
    end
    return S.yellow, S.onLight, nil, t.tagNotice, t.ticketDone(nameOf(d.other)), t.noReward
  elseif k == 12 then
    return S.yellow, S.onLight, nil, t.tagNotice, t.policeEscaped(nameOf(d.other)), ''
  elseif k == 13 then
    return S.yellow, S.onLight, nil, t.tagPolice, t.stopCancelled, t.stopCancelledSub
  elseif k == 14 then
    -- Thank-you hazards given: to a player (flag 1) or an AI car
    local to = d.flags % 2 == 1 and t.courtesyTo(nameOf(d.other, t.otherDriver)) or t.courtesyToAi
    return S.blue, S.text, fmtSigned(d.points), t.unit, t.courtesy, to
  elseif k == 15 then
    -- Thanked by a player (flag 1, with Cr) or by an AI car
    local from = d.flags % 2 == 1 and t.thanksFrom(nameOf(d.other, t.otherDriver)) or t.thanksFromAi
    return S.blue, S.text, fmtSigned(d.points), t.unit, from, t.courtesy, d.money > 0 and '+' .. fmtCr(d.money) or nil
  elseif k == 16 then
    -- A lane closure ahead: the closed lane (flag 8: right), what (rank) and how far (value, m)
    local side = math.floor(d.flags / 8) % 2 == 1 and t.side.right or t.side.left
    return S.yellow, S.onLight, nil, t.tagNotice, t.closureAhead(side), t.closureIn(t.closureKinds[d.rank] or t.closureKinds[1], d.value)
  elseif k == 17 then
    return S.blue, S.text, fmtSigned(d.points), t.unit, t.closurePassed, d.speed > 0 and t.closurePassedSub(d.speed) or ''
  end
  return nil
end

local function drawToast(d, x1, y1, a)
  local fill, cellColor, num, word, title, sub, amount = toastContent(d)
  if not fill then return end
  local w, h, cw = px(S.toastWidth), px(S.toastHeight), px(S.toastCell)
  rect(x1, y1, x1 + cw, y1 + h, fade(fill, a), px(S.radius), CF.Left)
  rect(x1 + cw, y1, x1 + w, y1 + h, fade(S.surfaceStrong, a), px(S.radius), CF.Right)
  local base = y1 + px(34.5)
  if num then
    local nf, uf = fNum('Bold'), fNum('SemiBold')
    local nw = measure(num, 24, nf)
    local uw = measure(word, 13, uf)
    local nx = x1 + (cw - nw - px(3) - uw) / 2
    textAt(num, 24, nx, base, fade(cellColor, a), nf)
    textAt(word, 13, nx + nw + px(3), base, fade(cellColor, a * 0.9), uf)
  else
    local font = word:find('^[%w!]+$') and fNum('Bold') or fText('Bold')
    textAt(word, fitSize(word, 15, font, 74), x1 + cw / 2, y1 + px(34), fade(cellColor, a), font, 0)
  end
  local tx = x1 + cw + px(16)
  local rx = x1 + w - px(16)
  if amount then rx = rx - textAt(amount, 19, rx, y1 + px(35.5), fade(S.text, a), fNum('SemiBold'), 1) - px(12) end
  if sub ~= '' then
    textClip(title, 17, tx, y1 + px(25.5), rx, fade(S.text, a), fText('SemiBold'))
    textClip(sub, 14, tx, y1 + px(45.5), rx, fade(S.label, a), fText())
  else
    textClip(title, 17, tx, y1 + px(35), rx, fade(S.text, a), fText('SemiBold'))
  end
end

-- Police stop card (under the status) and the move-over cue on the screen edge ---------------------------------------

local function stopTimeLeft(s)
  -- Counts down between the packets
  return math.max(0, s.timeLeft / 10 - (now - stopAt))
end

local function stopInstruction(t, s, side)
  if s.phase == 2 then return t.waitTitle, 3 end
  if s.inPlace then return t.holdTitle, 2 end
  if s.moveOver then return t.moveOverTitle(side), 1 end
  return t.stopTitle(side), 1
end

local function check(cx, cy, color)
  polyline({ vec2(cx - px(4.5), cy), vec2(cx - px(1.2), cy + px(3.2)), vec2(cx + px(4.8), cy - px(3.4)) }, color, px(1.8))
end

local function drawStop(x1, y1, w, a)
  local t = tr()
  local s = stop
  local sideKey = s.slowRight and 'right' or 'left'
  local side = t.side[sideKey]
  local title, current = stopInstruction(t, s, side)
  local L, R = x1 + px(20), x1 + w - px(20)
  local h = px(S.stopHeight)
  rect(x1, y1, x1 + w, y1 + h, fade(S.surfaceStrong, a), px(S.radius))

  -- Head: police tag (dims once when the stop comes), what it is, seconds left (red under 10 s, no blinking)
  local age = now - (s.appearedAt or now)
  local pulse = age < 0.6 and 1 - 0.45 * math.sin(age / 0.6 * math.pi) or 1
  local tw = tag(t.tagPolice, L, y1 + px(15), px(22), S.red, S.text, a * pulse)
  textAt(t.stopHead, labelSize(), L + tw + px(10), y1 + px(31), fade(S.label, a), fLabel())
  local left = stopTimeLeft(s)
  local warn = s.phase == 1 and left < 10
  local tb = y1 + px(34.6)
  local rx = R - textAt(t.seconds, 14, R, tb, fade(S.label, a), fText(), 1) - px(4)
  rx = rx - textAt(tostring(math.ceil(left)), 24, rx, tb, fade(warn and S.warnNum or S.text, a), fNum('SemiBold'), 1) - px(4)
  if t.timeLeft ~= '' then textAt(t.timeLeft, 14, rx, tb, fade(S.label, a), fText(), 1) end

  -- What to do, and where the police car is
  local tf = fText('SemiBold')
  textAt(title, fitSize(title, S.sizeTitle, tf, 500), L, y1 + px(74), fade(S.text, a), tf)
  local where = s.policeAhead and t.ahead or t.behind
  local car = s.policePlayer and t.policeCar or t.unmarked
  textAt(t.where(where, s.distance, car), 14, L, y1 + px(101.5), fade(S.label, a), fText())

  -- Measured speed, the limit, how much over
  hline(L, R, y1 + px(121), S.hair, a)
  local ls = labelSize()
  local mw = textAt(t.measured, ls, L, y1 + px(146), fade(S.label, a), fLabel())
  local bw = textAt(tostring(s.speed), S.sizeBig, L, y1 + px(186.5), fade(S.text, a), fNum('SemiBold'))
  bw = bw + px(4) + textAt('km/h', S.sizeUnit, L + bw + px(4), y1 + px(186.5), fade(S.label, a), fNum('Medium'))
  local fx = L + math.max(mw, bw) + px(22)
  vline(fx, y1 + px(145), y1 + px(190), S.hair, a)
  fx = fx + px(20)
  textAt(t.cap, ls, fx, y1 + px(157), fade(S.label, a), fLabel())
  local cw = textAt(tostring(s.cap), S.sizeValue, fx, y1 + px(186.5), fade(S.soft, a), fNum('SemiBold'))
  textAt('km/h', S.sizeUnit, fx + cw + px(4), y1 + px(186.5), fade(S.label, a), fNum('Medium'))
  if s.speed > s.cap then
    local over = string.format('+%d km/h', s.speed - s.cap)
    local ow = measure(over, 17, fNum('Bold')) + px(20)
    tag(over, R - ow, y1 + px(147), px(30), S.red, S.text, a, 17, fNum('Bold'))
  end

  -- What the stop will cost
  hline(L, R, y1 + px(204), S.hair, a)
  local pb = y1 + px(234)
  local px1 = L + textAt(t.afterStop, ls, L, pb, fade(S.label, a), fLabel()) + px(14)
  px1 = px1 + textAt(fmtYen(s.fine), 18, px1, pb + px(1), fade(S.text, a), fNum('SemiBold')) + px(14)
  textAt(fmtSigned(-s.ticketPoints) .. ' pt', 18, px1, pb + px(1), fade(S.negText, a), fNum('SemiBold'))
  local lx = R
  lx = lx - badge(t.license[s.licenseAfter] or '', lx, y1 + px(217), px(24), licenseColor(s.licenseAfter), a, 14, 1)
  if s.licenseAfter ~= s.license then
    lx = lx - px(8) - textAt('→', 15, lx - px(8), pb, fade(S.label, a), fNum('Regular'), 1) - px(8)
    badge(t.license[s.license] or '', lx, y1 + px(217), px(24), licenseColor(s.license), a, 14, 1)
  end

  -- Steps (GT7's pit menu tabs): ① slow side ｜ ② stop N s ｜ ③ fine
  hline(L, R, y1 + px(253), S.hair, a)
  local steps = t.steps(side, string.format('%g', s.holdTotal / 10))
  local free = R - L - px(28)
  local widths = { free * 1.55 / 3.55, free / 3.55 + px(14), free / 3.55 + px(14) }
  local sx = L
  local cy = y1 + px(277)
  for i = 1, 3 do
    local sw = widths[i]
    local cx = sx + (i > 1 and px(14) or 0)
    if i > 1 then vline(sx, y1 + px(268), y1 + px(288), S.hair, a) end
    local done, active = i < current, i == current
    local color = active and S.text or done and S.label or S.dim
    if active or done then
      circle(cx + px(10), cy, px(10), fade(color, a))
    else
      frame(cx, cy - px(10), cx + px(20), cy + px(10), fade(color, a), px(10), px(1.5))
    end
    if done then
      check(cx + px(10), cy, fade(S.onLight, a))
    else
      textAt(tostring(i), 12, cx + px(10), cy + px(4.3), fade(active and S.onLight or color, a), fNum('Bold'), 0)
    end
    textClip(steps[i], 15, cx + px(28), cy + px(5.4), sx + sw - px(4), fade(color, a), fText(active and 'Bold' or 'Medium'))
    if i == 2 and current == 2 and s.holdTotal > 0 then
      bar(cx, y1 + px(295), sx + sw - px(10), y1 + px(298), s.hold / s.holdTotal, S.text, S.track, a)
    end
    sx = sx + sw
  end

  -- Time left: a thin bar on the bottom edge
  local frac = s.timeTotal > 0 and left / (s.timeTotal / 10) or 0
  rect(x1, y1 + h - px(3), x1 + w, y1 + h, fade(S.timeTrack, a), px(S.radius), CF.Bottom)
  if frac > 0.001 then
    rect(x1, y1 + h - px(3), x1 + w * math.min(frac, 1), y1 + h, fade(warn and S.red or S.timeFill, a), px(S.radius), CF.BottomLeft)
  end
end

-- The side to move to: a tab on that edge of the screen with a chevron (the only thing that keeps moving)
local function drawEdgeCue(W, y, a, rightSide, label)
  local w, h = px(S.edgeWidth), px(S.edgeHeight)
  local x1 = rightSide and W - w or 0
  rect(x1, y, x1 + w, y + h, fade(S.surfaceStrong, a), px(S.radius), rightSide and CF.Left or CF.Right)
  local bx = rightSide and W - px(3) or 0
  rect(bx, y, bx + px(3), y + h, fade(S.red, a))
  local dir = rightSide and 1 or -1
  local nudge = (math.sin(now * 2 * math.pi / 1.2) * 0.5 + 0.5) * px(3) * dir
  local ox, oy = x1 + (w - px(40)) / 2 + nudge, y + px(32)
  local pts = rightSide and { 14, 8, 28, 20, 14, 32 } or { 26, 8, 12, 20, 26, 32 }
  polyline({ vec2(ox + px(pts[1]), oy + px(pts[2])), vec2(ox + px(pts[3]), oy + px(pts[4])), vec2(ox + px(pts[5]), oy + px(pts[6])) },
    fade(S.text, a), px(4.5))
  textAt(label, 15, x1 + w / 2, y + px(96), fade(S.text, a), fText('SemiBold'), 0)
end

-- Ticket card: in the place of the stop card ---------------------------------------------------------------------------

local function drawTicket(x1, y1, w, a)
  local t = tr()
  local k = ticket
  local L, R = x1 + px(20), x1 + w - px(20)
  local h = px(S.ticketHeight)
  rect(x1, y1, x1 + w, y1 + h, fade(S.surfaceStrong, a), px(S.radius))
  rect(x1, y1, x1 + w, y1 + px(3), fade(S.red, a), px(S.radius), CF.Top)

  local tw = tag(t.tagPolice, L, y1 + px(17), px(22), S.red, S.text, a)
  textAt(k.escaped and t.escapedHead or t.ticketFinal, 17, L + tw + px(10), y1 + px(34.5), fade(S.text, a), fText('SemiBold'))

  -- The violation: the measured speed and the limit
  local vb = y1 + px(73.5)
  if k.escaped then
    textAt(t.escape, 21, L, vb, fade(S.text, a), fText('SemiBold'))
  else
    local vx = L + textAt(t.speeding, 21, L, vb, fade(S.text, a), fText('SemiBold')) + px(8)
    vx = vx + textAt(k.speed .. ' km/h', 21, vx, vb, fade(S.text, a), fNum('SemiBold')) + px(6)
    textAt(t.capNote(k.cap), 15, vx, vb, fade(S.label, a), fText('Medium'))
  end

  -- Points, licence, clean streak
  hline(L, R, y1 + px(95), S.hair, a)
  local rows = { t.points, t.licenseLabel, t.clean }
  for i, label in ipairs(rows) do
    local ry = y1 + px(96) + px(46) * (i - 1)
    local center = ry + px(23)
    textAt(label, 15, L, center + px(5.4), fade(S.label, a), fText('Medium'))
    if i == 1 then
      textAt(fmtSigned(-k.points) .. ' pt', 19, R, center + px(6.8), fade(S.negText, a), fNum('SemiBold'), 1)
    elseif i == 2 then
      if k.before ~= k.license then
        local lx = R - badge(t.license[k.license] or '', R, center - px(13), px(26), licenseColor(k.license), a, 15, 1)
        lx = lx - px(10) - textAt('→', 16, lx - px(10), center + px(5.8), fade(S.label, a), fNum('Regular'), 1) - px(10)
        badge(t.license[k.before] or '', lx, center - px(13), px(26), licenseColor(k.before), a, 15, 1)
      else
        textAt(t.unchanged(t.license[k.license] or ''), 16, R, center + px(5.8), fade(S.label, a), fText('Medium'), 1)
      end
    else
      textAt(t.cleanReset, 16, R, center + px(5.8), fade(S.label, a), fText('Medium'), 1)
    end
    hline(L, R, ry + px(45), S.hairSoft, a)
  end

  -- The fine, and the money left
  textAt(t.fine, 15, L, y1 + px(302), fade(S.label, a), fText('Medium'))
  textAt(fmtYen(k.fine), S.sizeBig, R, y1 + px(282.5), fade(S.text, a), fNum('SemiBold'), 1)
  if status then
    local mw = textAt(fmtYen(status.money), 13.5, R, y1 + px(309), fade(S.label, a), fNum('Medium'), 1)
    textAt(t.money, 13.5, R - mw - px(4), y1 + px(309), fade(S.label, a), fText('Medium'), 1)
  end
end

-- Police radio (top corner opposite the column) and the target frame ---------------------------------------------------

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

-- GT7's navigation arrow, turned towards the car
local function arrow(cx, cy, angle, color)
  local rad = math.rad(angle)
  local cs, sn = math.cos(rad), math.sin(rad)
  local function rot(x, y) return vec2(cx + px(x * cs - y * sn), cy + px(x * sn + y * cs)) end
  local top, notch = rot(0, -7.5), rot(0, 2.5)
  triangle(top, rot(6, 5.5), notch, color)
  triangle(top, notch, rot(-6, 5.5), color)
end

local function drawRadio(x1, y1, a)
  local t = tr()
  local r = radio
  local w = px(S.radioWidth)

  -- Header: police tag, radio, on duty
  rect(x1, y1, x1 + w, y1 + px(40), fade(S.surfaceStrong, a), px(S.radius), CF.Top)
  local tw = tag(t.tagPolice, x1 + px(14), y1 + px(9), px(22), S.red, S.text, a)
  textAt(t.radio, 16, x1 + px(14) + tw + px(10), y1 + px(25.8), fade(S.text, a), fText('SemiBold'))
  local dutyLeft = r and math.max(0, r.duty - math.floor(now - radioAt)) or 0
  local own = r and r.stopId ~= 255
  local onDuty = dutyLeft > 0 or own
  local dutyText = dutyLeft > 0 and t.onDuty(dutyLeft) or own and t.onDutyStop or t.standby
  local dw = textAt(dutyText, 14, x1 + w - px(14), y1 + px(25), fade(onDuty and S.dutyText or S.label, a), fText('SemiBold'), 1)
  circle(x1 + w - px(14) - dw - px(11), y1 + px(20), px(4), fade(onDuty and S.duty or S.dim, a))
  local y = y1 + px(40)

  -- Own stop
  if own then
    rect(x1, y, x1 + w, y + px(48), fade(S.surfaceStrong, a))
    hline(x1, x1 + w, y, S.hair, a)
    local ow = tag(t.ownStop, x1 + px(14), y + px(13), px(22), S.red, S.text, a)
    local phase = r.stopPhase == 2 and t.ownStopped or t.ownRequested
    textClip(nameOf(r.stopId), 16, x1 + px(24) + ow, y + px(21), x1 + w - px(14), fade(S.text, a), fText('SemiBold'))
    textClip(phase, 13.5, x1 + px(24) + ow, y + px(39), x1 + w - px(14), fade(S.label, a), fText())
    y = y + px(48)
  end

  -- Flagged cars (GT7's leaderboard rows): the next one to stop is the light row
  local suspended = status and status.suspended > 0
  if suspended or #r.targets == 0 then
    y = y + px(4)
    rect(x1, y, x1 + w, y + px(46), fade(S.surface, a), px(S.radiusCell))
    local msg = suspended and t.suspended(minutesLeft(status.suspended, statusAt)) or t.noTargets
    textClip(msg, 15, x1 + px(14), y + px(28.5), x1 + w - px(14), fade(suspended and S.negText or S.label, a), fText(suspended and 'SemiBold' or nil))
    y = y + px(46)
  else
    for _, target in ipairs(r.targets) do
      y = y + px(4)
      local sel = target.next
      local _, c = carOf(target.id)
      local dist, angle = relative(c)
      rect(x1, y, x1 + px(46), y + px(46), fade(sel and S.cellLight or S.cellDark, a), px(S.radiusCell))
      if angle then arrow(x1 + px(23), y + px(23), angle, fade(sel and S.red or S.label, a)) end
      rect(x1 + px(50), y, x1 + w - px(78), y + px(46), fade(sel and S.cellLight or S.surface, a), px(S.radiusCell))
      textClip(nameOf(target.id), 16, x1 + px(62), y + px(20), x1 + w - px(84), fade(sel and S.onLight or S.text, a), fText('SemiBold'))
      local meta = dist and string.format('%s %d m', dirText(angle), math.floor(dist + 0.5)) or ''
      if sel then meta = meta ~= '' and meta .. t.sep .. t.nextTarget or t.nextTarget end
      textClip(meta, 13.5, x1 + px(62), y + px(38.5), x1 + w - px(84), fade(sel and S.onLightLabel or S.label, a), fText())
      rect(x1 + w - px(74), y, x1 + w, y + px(46), fade(sel and S.red or S.cellDark, a), px(S.radiusCell))
      textAt(tostring(target.kph), 19, x1 + w - px(37), y + px(24), fade(S.text, a), fNum('Bold'), 0)
      textAt('km/h', 13, x1 + w - px(37), y + px(39), fade(S.text, a * 0.9), fNum('Medium'), 0)
      y = y + px(46)
    end
  end

  -- Keys and what they do
  local kx, ky = x1, y + px(10)
  for _, key in ipairs(t.keys) do
    local f = fText('SemiBold')
    local kw = measure(key, 13, f) + px(16)
    rect(kx, ky, kx + kw, ky + px(24), fade(S.keyFill, a), px(S.radiusTag))
    frame(kx, ky, kx + kw, ky + px(24), fade(S.cellBorder, a), px(S.radiusTag))
    textAt(key, 13, kx + kw / 2, ky + px(16.7), fade(S.text, a), f, 0)
    kx = kx + kw + px(6)
  end
  textAt(t.hint(r.requestMeters), 13.5, x1 + px(4), ky + px(45), fade(S.hint, a), fText())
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
  ui.drawRect(p1, p2, fade(S.red, a), px(6), CF.All, px(2))
  local me = ac.getCar(0)
  local meters = me and (c.position - me.position):length() or dist
  local label = string.format('%d km/h · %d m', target.kph, math.floor(meters + 0.5))
  local f = fNum('SemiBold')
  local lw = measure(label, 13.5, f) + px(14)
  local lx, ly = (p1.x + p2.x) / 2 - lw / 2, p2.y + px(5)
  rect(lx, ly, lx + lw, ly + px(22), fade(S.red, a), px(S.radiusTag))
  textAt(label, 13.5, lx + lw / 2, ly + px(15.9), fade(S.text, a), f, 0)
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

-- Options window (CSP's online extras menu) ------------------------------------------------------------------------------

local optionsHover = nil -- the option under the mouse: its row gets the white frame and its help line

local function drawOptionsWindow()
  local t = tr()
  local o = ui.getCursor()
  local W0 = S.optWidth
  local hover = nil
  local close = false
  local saved, savedShadows = sc, shadows
  sc, shadows = 1, false

  local function at(x, y) return vec2(o.x + x, o.y + y) end
  local function box(x, y, w, h, color, radius, flags) ui.drawRectFilled(at(x, y), at(x + w, y + h), color, radius or 0, flags) end
  local function txt(str, size, x, baseline, color, font, align) return textAt(str, size, o.x + x, o.y + baseline, color, font, align) end
  local function hit(id, x, y, w, h)
    ui.setCursor(at(x, y))
    local clicked = ui.invisibleButton(id, vec2(w, h))
    local over = ui.itemHovered and ui.itemHovered()
    return clicked, over
  end
  local function section(label, y)
    box(0, y, W0, 30, rgbm(1, 1, 1, 0.08), 4)
    txt(label, 15, W0 / 2, y + 20, hex('#DDE2E9'), fText('SemiBold'), 0)
    return y + 38
  end
  local function row(key, y, h)
    box(0, y, W0, h, rgbm(1, 1, 1, 0.025), 4)
    local selected = optionsHover == key
    ui.drawRect(at(0, y), at(W0, y + h), selected and S.text or rgbm(1, 1, 1, 0.07), 4, CF.All, selected and 2 or 1)
  end
  local function head(label, value, y)
    txt(label, 15, 16, y + 24, hex('#E9ECF1'), fText('SemiBold'))
    if value then txt(value, 16, 16, y + 47, S.text, fText()) end
  end
  -- A light (selected) or dark choice; returns clicked, hovered
  local function choice(id, label, x, y, w, h, on, size)
    local clicked, over = hit(id, x, y, w, h)
    box(x, y, w, h, on and S.cellLight or rgbm(1, 1, 1, over and 0.14 or 0.08), 2)
    txt(label, size or 14, x + w / 2, y + h / 2 + (size or 14) * 0.36, on and S.onLight or hex('#C9CFD8'), fText('SemiBold'), 0)
    return clicked, over
  end

  local y = section(t.optDisplay, 0)

  -- Show the HUD: a switch, and the key
  row('visible', y, 64)
  head(t.optShow, opts.visible and t.optOn or t.optOff, y)
  local swx, swy = W0 - 16 - 52, y + 18
  local clicked, over = hit('##acgHudVisible', swx, swy, 52, 28)
  box(swx, swy, 52, 28, opts.visible and S.cellLight or rgbm(1, 1, 1, 0.18), 14)
  local knob = opts.visible and swx + 52 - 17 or swx + 17
  ui.drawRectFilled(at(knob - 11, swy + 3), at(knob + 11, swy + 25), opts.visible and S.onLight or S.label, 11)
  if clicked then setOption('visible', not opts.visible) end
  if over then hover = 'visible' end
  local kx = swx - 14 - 120
  local bound = false
  if toggleKey then
    -- AC's binding button: click, then press the new key
    ui.setCursor(at(kx, y + 17))
    bound = pcall(function() toggleKey:control(vec2(120, 30)) end)
    if bound and ui.itemHovered and ui.itemHovered() then hover = 'visible' end
  end
  if not bound and (toggleKey or toggleShortcut) then
    ui.drawRect(at(kx, y + 17), at(kx + 120, y + 47), S.cellBorder, 4, CF.All, 1)
    txt('Alt + H', 15, kx + 60, y + 37.5, S.text, fNum('SemiBold'), 0)
  end
  if toggleKey or toggleShortcut then txt(t.optKey, 12.5, kx - 8, y + 37, S.label, fText(), 1) end
  y = y + 72

  -- Mode: full, compact, toasts only
  row('mode', y, 64)
  head(t.optMode, t.modes[opts.mode], y)
  local sx = W0 - 16
  for i = 3, 1, -1 do
    local key = ({ 'full', 'compact', 'notify' })[i]
    local label = t.modes[key]
    local w = measure(label, 14, fText('SemiBold')) + 28
    sx = sx - w
    local c, ov = choice('##acgHudMode' .. key, label, sx, y + 15, w, 34, opts.mode == key)
    if c then setOption('mode', key) end
    if ov then hover = 'mode' end
    sx = sx - 2
  end
  y = y + 72

  -- Size: 75 to 150 %
  row('size', y, 70)
  head(t.optSize, string.format('%d%%', math.floor(opts.scale * 100 + 0.5)), y)
  local slx, slw = 130, W0 - 130 - 20
  local styled = ui.pushStyleColor and ui.StyleColor and ui.StyleColor.FrameBg
  if styled then
    ui.pushStyleColor(ui.StyleColor.FrameBg, rgbm(1, 1, 1, 0.10))
    ui.pushStyleColor(ui.StyleColor.FrameBgHovered, rgbm(1, 1, 1, 0.14))
    ui.pushStyleColor(ui.StyleColor.FrameBgActive, rgbm(1, 1, 1, 0.18))
    ui.pushStyleColor(ui.StyleColor.SliderGrab, S.cellLight)
    ui.pushStyleColor(ui.StyleColor.SliderGrabActive, S.text)
  end
  ui.setCursor(at(slx, y + 14))
  if ui.setNextItemWidth then ui.setNextItemWidth(slw) end
  local value, changed = ui.slider('##acgHudSize', opts.scale * 100, 75, 150, '%.0f%%')
  if ui.itemHovered and ui.itemHovered() then hover = 'size' end
  if styled then ui.popStyleColor(5) end
  if changed and tonumber(value) then setOption('scale', math.floor(value / 5 + 0.5) * 5 / 100) end
  for _, mark in ipairs({ 75, 100, 125, 150 }) do
    txt(tostring(mark), 12, slx + slw * (mark - 75) / 75, y + 58, S.dim, fNum('Medium'), mark == 75 and -1 or mark == 150 and 1 or 0)
  end
  y = y + 78

  -- Corner: 2 × 2
  row('corner', y, 84)
  head(t.optCorner, t.corners[opts.corner], y)
  local gw, gh = 64, 30
  local gx, gy = W0 - 16 - gw * 2 - 6, y + 10
  for i, key in ipairs({ 'tl', 'tr', 'bl', 'br' }) do
    local cx = gx + ((i - 1) % 2) * (gw + 6)
    local cy = gy + math.floor((i - 1) / 2) * (gh + 4)
    local c, ov = choice('##acgHudCorner' .. key, t.corners[key], cx, cy, gw, gh, opts.corner == key, 12.5)
    if c then setOption('corner', key) end
    if ov then hover = 'corner' end
  end
  y = y + 92

  -- The police always show
  y = section(t.optNotice, y)
  box(0, y, W0, 44, rgbm(1, 1, 1, 0.025), 4)
  local tw = tag(t.tagPolice, o.x + 16, o.y + y + 11, 22, S.red, S.text, 1)
  textClip(t.optAlways, 14, o.x + 16 + tw + 10, o.y + y + 27, o.x + W0 - 10, hex('#D7DCE3'), fText())
  y = y + 56

  -- Defaults, close
  local bw, bh = 150, 38
  local bx = W0 / 2 - bw - 6
  local c1 = hit('##acgHudReset', bx, y, bw, bh)
  box(bx, y, bw, bh, rgbm(1, 1, 1, 0.10), bh / 2)
  txt(t.optReset, 15, bx + bw / 2, y + bh / 2 + 5.4, S.text, fText('SemiBold'), 0)
  if c1 then
    for k, v in pairs(OPTION_DEFAULTS) do setOption(k, v) end
  end
  local c2 = hit('##acgHudClose', W0 / 2 + 6, y, bw, bh)
  box(W0 / 2 + 6, y, bw, bh, S.cellLight, bh / 2)
  txt(t.optClose, 15, W0 / 2 + 6 + bw / 2, y + bh / 2 + 5.4, S.onLight, fText('SemiBold'), 0)
  if c2 then close = true end
  y = y + bh + 12

  -- One line about the option under the mouse
  txt(t.help[hover or optionsHover or 'none'] or t.help.none, 13.5, W0 / 2, y + 14, hex('#D7DCE3'), fText(), 0)
  y = y + 24
  ui.setCursor(at(0, y))
  if ui.dummy then ui.dummy(vec2(W0, 1)) end

  optionsHover = hover
  sc, shadows = saved, savedShadows
  return close
end

local removeOptions = nil
local function registerOptions()
  if not ui.registerOnlineExtra or not ui.getCursor or not ui.setCursor or not ui.invisibleButton or not ui.slider then return end
  local t = tr()
  local flags = ui.OnlineExtraFlags and ui.OnlineExtraFlags.Tool or nil
  local icon = ui.Icons and ui.Icons.Settings or nil
  local ok, remove = pcall(ui.registerOnlineExtra, icon, { title = t.optTitle, tooltip = t.optTooltip }, nil, function()
    local okDraw, result = pcall(drawOptionsWindow)
    if okDraw then return result == true end
    if ac.log then ac.log('ACG HUD options: ' .. tostring(result)) end
    sc, shadows = 1, true
    if ui.text then ui.text(tostring(result)) end
    return false
  end, nil, flags)
  if ok and type(remove) == 'function' then removeOptions = remove end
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
  if togglePressed() then setOption('visible', not opts.visible) end

  if status then
    local k = 1 - math.exp(-(dt or 0) * 8)
    shown.points = shown.points + (status.points - shown.points) * k
    shown.money = shown.money + (status.money - shown.money) * k
    if math.abs(shown.money - status.money) < 1 then shown.money = status.money end
    local frac = status.bonusKm > 0 and status.cleanKm / status.bonusKm or 0
    if frac < shown.bonus - 0.5 then shown.bonus = frac end -- the bonus was reached: start again from the left
    shown.bonus = shown.bonus + (frac - shown.bonus) * k
  end
  -- No update for 3 s (the end was missed): the card goes
  if stop and (now - stopAt > 3) then stop.ended = true end
  if now - calibrated > 1 then
    calibrated = now
    pcall(calibrateSide)
  end
end

local function draw()
  local uiState = ac.getUI()
  local W, H = uiState.windowSize.x, uiState.windowSize.y
  local dt = uiState.dt or 0.016

  local sim = ac.getSim()
  if sim and (sim.isReplayActive or sim.isInMainMenu) then return end

  scr = math.min(math.max(H / 1080, 0.7), 2.5)
  sc = scr * opts.scale
  -- The column takes at most 45 % of the width (4:3, narrow windows; 16:9 gets the full 150 %)
  if S.column * sc > W * 0.45 then sc = W * 0.45 / S.column end

  -- One column in a corner: status, police card, toasts (from the bottom up in the bottom corners)
  local right = opts.corner == 'tr' or opts.corner == 'br'
  local bottom = opts.corner == 'br' or opts.corner == 'bl'
  local m = S.margin * scr
  local colW = px(S.column)
  local edgeX = right and W - m or m
  local colX = right and edgeX - colW or edgeX
  local out = right and 1 or -1 -- slides come from the screen edge
  local dir = bottom and -1 or 1
  local cursor = bottom and H - m or m
  local relayout = easeOut((now - optionsChangedAt) / S.relayout)
  local function place(h) return bottom and cursor - h or cursor end

  hudAlpha = step(hudAlpha, opts.visible, dt)

  -- Status (hidden with the HUD and in toasts only mode)
  shown.alpha = step(shown.alpha, status ~= nil and opts.visible and opts.mode ~= 'notify', dt)
  if status and shown.alpha > 0 then
    local a = easeOut(shown.alpha) * relayout
    local compact = opts.mode == 'compact'
    local h = compact and px(S.compactHeight) or statusHeight()
    local y1 = place(h)
    if compact then drawCompactBox(edgeX, right, y1, a) else drawStatus(colX, y1, colW, a) end
    cursor = cursor + dir * (h + px(S.gap)) * easeOut(shown.alpha)
  end

  -- Police: the stop card, then the ticket in the same place. Always shown (hidden HUD, compact, toasts only)
  stopAlpha = step(stopAlpha, stop ~= nil and not stop.ended, dt, S.cardIn)
  if stop and stop.ended and stopAlpha <= 0 then stop = nil end
  if ticket then
    local visible = now - ticket.born < S.ticketLife
    ticket.alpha = step(ticket.alpha or 0, visible, dt, S.cardIn)
    if ticket.alpha <= 0 and not visible then ticket = nil end
  end
  local slot = 0
  if stop and stopAlpha > 0 then
    local a = easeOut(stopAlpha)
    local h = px(S.stopHeight)
    drawStop(colX + (1 - a) * px(S.slide) * out, place(h), colW, a * relayout)
    slot = math.max(slot, (h + px(S.gap)) * a)
  end
  if ticket and ticket.alpha > 0 then
    local a = easeOut(ticket.alpha)
    local h = px(S.ticketHeight)
    drawTicket(colX + (1 - a) * px(S.slide) * out, place(h), colW, a * relayout)
    slot = math.max(slot, (h + px(S.gap)) * a)
  end
  cursor = cursor + dir * slot

  -- Toasts (hidden with the HUD; they still age)
  for i = #toasts, 1, -1 do
    local d = toasts[i]
    if now - d.born > d.life + S.fadeOut then table.remove(toasts, i) end
  end
  local tw, th = px(S.toastWidth), px(S.toastHeight)
  local tx = right and edgeX - tw or edgeX
  local k = math.min(1, dt * 14)
  for _, d in ipairs(toasts) do
    if now >= d.born and hudAlpha > 0 then
      local age = now - d.born
      local inA = easeOut(age / S.fadeIn)
      local outA = 1 - easeIn((age - d.life) / S.fadeOut)
      local a = math.min(inA, outA) * easeOut(hudAlpha) * relayout
      local target = place(th)
      d.y = d.y and d.y + (target - d.y) * k or target
      local dx = ((1 - inA) * px(S.slide) + (1 - outA) * px(S.slideOut)) * out
      if a > 0 then drawToast(d, tx + dx, d.y, a) end
      cursor = cursor + dir * (th + px(S.toastGap))
    else
      d.y = nil
    end
  end

  -- Move-over cue on the edge of the side to move to, while the player hasn't moved there; away from the column
  if stop and stopAlpha > 0 and stop.phase == 1 and not stop.inPlace then
    local eh = px(S.edgeHeight)
    local ey = H * S.edgeTop / 1080
    if stop.slowRight == right then
      -- The column spans from its corner to the cursor
      local top, low = m, cursor
      if bottom then top, low = cursor, H - m end
      if ey < low and ey + eh > top then ey = bottom and top - px(16) - eh or low + px(16) end
      ey = math.min(math.max(ey, 0), H - eh)
    end
    drawEdgeCue(W, ey, easeOut(stopAlpha), stop.slowRight, tr().arrow(tr().side[stop.slowRight and 'right' or 'left']))
  end

  -- Police players: the radio in the top corner opposite the column (hidden with the HUD)
  radioAlpha = step(radioAlpha, opts.visible and status ~= nil and status.police and radio ~= nil and now - radioAt < 4, dt)
  if radioAlpha > 0 and radio then
    local a = easeOut(radioAlpha)
    drawRadio(right and m or W - m - px(S.radioWidth), m, a)
    -- The frame is extra: if it fails (projection), the rest still draws
    local ok, err = pcall(drawTargetFrame, W, H, a)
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
    if removeOptions then pcall(removeOptions) end
  end
end

if supported then
  sayHello(1)
  registerOptions()
end
