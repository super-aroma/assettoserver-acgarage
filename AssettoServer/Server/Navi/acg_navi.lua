-- ACGarage Navi (AssettoServer, Navi).
-- The in-game car navigation: a 16:9 window with the road map of the server (/acg/navi/graph), the player's car, the
-- landmarks, a destination pin and its route (/acg/navi/route), spoken guidance (clips of the server's voice pack,
-- ui.MediaPlayer) with a text panel for everything that is said, an internet radio that the voice lowers while it
-- speaks, and teleports the server decides (ACG_NaviTeleport). A script of its own next to the HUD's: a fault here
-- does not take the HUD down.
-- The window is closed until the player opens it (CSP's online extras menu, or a key: Alt+N by default); while
-- guidance runs with the window closed, a small strip shows the next manoeuvre. Position, size and options are kept
-- with ac.storage. Every optional CSP function is checked before use; if drawing keeps failing the navi switches
-- itself off and says so once in the log.
-- Coordinates: x is east, z is south (AC's map.png): north-up means x to the right and z down.

local VERSION = 1

-- Style ----------------------------------------------------------------------------------------------------------------
-- The HUD's tokens (acg_driving.lua) where the same thing is meant. Sizes are pixels at 1080p, scaled with the screen
-- height and the width of the window.

local function hex(h, a)
  return rgbm(tonumber(h:sub(2, 3), 16) / 255, tonumber(h:sub(4, 5), 16) / 255, tonumber(h:sub(6, 7), 16) / 255, a or 1)
end

local S = {
  -- The window is a tool the player opens, not an overlay on the road: a solid dark panel
  panel = rgbm(13 / 255, 16 / 255, 22 / 255, 0.97),
  title = rgbm(20 / 255, 24 / 255, 32 / 255, 1),
  mapBg = hex('#10141B'),
  surface = rgbm(11 / 255, 14 / 255, 19 / 255, 0.62),
  surfaceStrong = rgbm(11 / 255, 14 / 255, 19 / 255, 0.88),
  cellDark = rgbm(22 / 255, 27 / 255, 35 / 255, 0.92),
  cellBorder = rgbm(1, 1, 1, 0.28),
  cellLight = hex('#E4E7EC'),
  onLight = hex('#12151B'),
  hair = rgbm(1, 1, 1, 0.14),
  hairSoft = rgbm(1, 1, 1, 0.08),
  track = rgbm(1, 1, 1, 0.16),
  shadow = rgbm(0, 0, 0, 0.55),
  text = hex('#FFFFFF'),
  label = hex('#AEB6C4'),
  dim = hex('#788293'),
  soft = hex('#E6E9EE'),
  -- Colours mean something: red refusal or warning, blue the route and what is on, yellow the destination
  red = hex('#C8352B'),
  negText = hex('#FF7A6E'),
  blue = hex('#2F93DA'),
  yellow = hex('#E2BD3A'),
  green = hex('#5CC48E'),
  -- The guidance panel and the sentence under it: white on the green of an expressway guide sign
  sign = hex('#00693E', 0.97),
  signDeep = hex('#00522F', 0.97),
  signCell = hex('#003F24'),
  signBorder = rgbm(1, 1, 1, 0.7),
  signSoft = hex('#DDF1E6'),
  -- Map
  road = hex('#8C95A5'),
  roadRamp = hex('#667082'),
  roadEdge = hex('#06080C'),
  route = hex('#3BA0F0'),
  routeEdge = hex('#0A2540'),
  routeDone = hex('#3BA0F0', 0.35),
  carFill = hex('#FFFFFF'),
  carEdge = hex('#0B0E13'),
  player = hex('#C9CFD8'),
  lmPa = hex('#2F6FB8'),
  lmSt = hex('#D6AE4C'),
  lmSp = hex('#5E6675'),
  -- Fonts (DirectWrite), as the HUD
  fontText = 'Segoe UI',
  fontJa = 'Yu Gothic UI',
  fontNum = 'Segoe UI',
  ascent = 1.08,
  -- Sizes
  winX = 40, winY = 300, winW = 480, winMin = 320, winMax = 1280,
  titleH = 30,
  button = 28,
  guideH = 58,
  barH = 40,
  rowH = 36,
  stripW = 360, stripH = 72,
  radius = 4,
  radiusTag = 3,
  grip = 16,
  sizeLabel = 13,
  sizeText = 14.5,
  sizeTitle = 15,
  sizeBig = 27,
  sizeMin = 11.5,
  -- Motion
  fade = 0.2,
}

-- Configuration from the server (the script's INI section). Everything else comes from /acg/navi/info
local cfg = { language = 'ja', directionSign = -1 }
if ac.configValues then
  local ok, values = pcall(ac.configValues, { language = 'ja', directionSign = -1 })
  if ok and type(values) == 'table' then
    cfg.language = values.language == 'en' and 'en' or 'ja'
    -- What physics.setCarPosition takes as its direction, as a factor of the way the car is to face (the server's
    -- TeleportCarPacket.DirectionSign: the one place to change)
    cfg.directionSign = tonumber(values.directionSign) == 1 and 1 or -1
  end
end
local lang = cfg.language

-- Small helpers ------------------------------------------------------------------------------------------------------

local function clamp(v, lo, hi) return math.min(math.max(v, lo), hi) end
local function fade(c, a) return rgbm(c.r, c.g, c.b, c.mult * a) end
local function easeOut(t) t = clamp(t, 0, 1) return 1 - (1 - t) ^ 3 end

-- A call of a function that may not be there or may fail: nil then. (Functions of CSP are not all Lua functions:
-- some are C functions of the FFI, whose type is "cdata". Anything that is there is called.)
local function try(fn, ...)
  if fn == nil then return nil end
  local ok, a, b = pcall(fn, ...)
  if ok then return a, b end
  return nil
end

-- A method of a CSP object (media player, control button): nil when it is missing or fails
local function member(object, name) return object[name] end
local function method(object, name, ...)
  if object == nil then return nil end
  local found, fn = pcall(member, object, name)
  if not found or fn == nil then return nil end
  local ok, a, b = pcall(fn, object, ...)
  if ok then return a, b end
  return nil
end

-- The first bytes of a text, never cut inside a character
local function utf8cut(s, bytes)
  if #s <= bytes then return s end
  local cut = bytes
  while cut > 0 do
    local b = s:byte(cut + 1)
    if b < 0x80 or b >= 0xC0 then break end
    cut = cut - 1
  end
  return s:sub(1, cut)
end

local logged = {}
local function logOnce(key, message)
  if logged[key] then return end
  logged[key] = true
  if ac.log then pcall(ac.log, 'ACG Navi: ' .. tostring(message)) end
end

local function patchCode()
  local code = try(ac.getPatchVersionCode)
  return tonumber(code) or 0
end

-- A clock for measuring (the diagnostics page); the script's own time otherwise
local now = 0
local function clock()
  local t = try(os.preciseClock)
  return tonumber(t) or now
end

-- Texts ----------------------------------------------------------------------------------------------------------------

local T = {
  ja = {
    title = 'ナビ', menuTitle = 'ACGarage ナビ', menuTooltip = '地図・ルート案内・ラジオ',
    here = '現在地', north = '北が上', heading = '進行方向が上', zoomIn = '拡大', zoomOut = '縮小',
    landmarks = 'ランドマーク', radio = 'ラジオ', settings = '設定', diagnostics = '診断', close = '閉じる', back = '戻る',
    loading = '地図を読み込んでいます', noMap = 'このサーバーには道路地図がありません', noServer = 'サーバーに接続できません',
    mapFailed = '地図を読み込めませんでした',
    destination = '目的地', pin = '地図の地点', searching = 'ルートを探しています', noRoute = 'ルートが見つかりませんでした',
    routeFailed = 'ルートを取得できませんでした', startGuide = '案内開始', stopGuide = '案内中止', clear = '消去',
    guiding = '案内中', remaining = '残り', arrived = '目的地周辺です', offRoute = 'ルートを外れました', rerouting = 'ルートを再探索します',
    newRoute = '新しいルートで案内します', straight = 'しばらく道なりです', min = '分', about = '約',
    guideTo = 'ここへ案内', teleport = 'テレポート', teleportHere = 'ここへ移動', all = 'すべて',
    noLandmarks = 'ランドマークがありません', asking = '確認中…', moved = '移動しました',
    refused = {
      [1] = 'このサーバーではテレポートできません',
      [2] = function(s) return string.format('停車してから移動できます（あと %d 秒）', s) end,
      [3] = '取り締まり中は移動できません',
      [4] = function(s) return string.format('接触のあとは移動できません（あと %d 秒）', s) end,
      [5] = function(s) return 'あと ' .. (s >= 60 and string.format('%d 分 %d 秒', math.floor(s / 60), s % 60) or string.format('%d 秒', s)) end,
      [6] = '空いている場所がありません',
      [7] = 'ランドマークにだけ移動できます',
      [8] = 'パトカーは移動できません',
      [9] = 'CSP 0.2.0 以上が必要です',
      [10] = '移動できる場所がありません',
      timeout = 'サーバーから返事がありません',
    },
    play = '再生', stop = '停止', nowPlaying = '再生中', stopped = '停止中', streamer = '配信モード', streamerOn = '配信モード（ラジオは消音）',
    volume = '音量', addStation = '局を追加', paste = '貼り付けて追加', remove = '削除', addHint = 'メニューの「ACGarage ナビ」で URL を入力できます',
    noRadio = 'このサーバーではラジオを使えません', noPlayer = 'この CSP では音声を再生できません', badUrl = 'http(s) の URL ではありません',
    connecting = '接続中…', noSound = '音が出ていないようです', preset = '標準', mine = '自分の局',
    voice = '音声案内', voiceVol = '案内の音量', radioVol = 'ラジオの音量', mapMode = '地図の向き', units = '距離の単位', cautions = '合流・車線の注意',
    chime = '案内チャイム',
    strip = '閉じている間の案内表示', reset = '既定に戻す', on = 'オン', off = 'オフ', key = '切り替えキー', show = 'ナビを表示',
    voiceNone = '音声パックがありません（文字で案内します）', voiceFailed = '音声が出ていないようです（文字の案内は出ます）',
    voiceCredit = function(c) return '音声合成: ' .. c end,
    search = '検索', stationName = '局の名前', stationUrl = 'URL', add = '追加', added = '追加しました', full = '局はこれ以上追加できません',
    copy = '結果をコピー', copied = 'コピーしました', copyLog = 'CSP のログに書きました', test = 'テスト', run = '実行',
    scaleM = 'm', scaleKm = 'km',
  },
  en = {
    title = 'NAVI', menuTitle = 'ACGarage Navi', menuTooltip = 'Map, guidance and radio',
    here = 'My position', north = 'North up', heading = 'Heading up', zoomIn = 'Zoom in', zoomOut = 'Zoom out',
    landmarks = 'Landmarks', radio = 'Radio', settings = 'Settings', diagnostics = 'Diagnostics', close = 'Close', back = 'Back',
    loading = 'Loading the map', noMap = 'This server has no road map', noServer = 'No connection to the server',
    mapFailed = 'The map could not be loaded',
    destination = 'Destination', pin = 'Point on the map', searching = 'Looking for a route', noRoute = 'No route found',
    routeFailed = 'The route could not be loaded', startGuide = 'Start', stopGuide = 'Stop', clear = 'Clear',
    guiding = 'Guiding', remaining = 'left', arrived = 'You have arrived', offRoute = 'Off the route', rerouting = 'Looking for a new route',
    newRoute = 'New route', straight = 'Follow the road', min = 'min', about = '',
    guideTo = 'Guide', teleport = 'Teleport', teleportHere = 'Move here', all = 'All',
    noLandmarks = 'No landmarks', asking = 'Asking…', moved = 'Moved',
    refused = {
      [1] = 'No teleport on this server',
      [2] = function(s) return string.format('Stop the car first (%d s)', s) end,
      [3] = 'Not during a police stop',
      [4] = function(s) return string.format('Not after a contact (%d s)', s) end,
      [5] = function(s) return 'Wait ' .. (s >= 60 and string.format('%d min %d s', math.floor(s / 60), s % 60) or string.format('%d s', s)) end,
      [6] = 'No free place there',
      [7] = 'Landmarks only',
      [8] = 'Police cars do not teleport',
      [9] = 'Needs CSP 0.2.0 or newer',
      [10] = 'No place to move to',
      timeout = 'No answer from the server',
    },
    play = 'Play', stop = 'Stop', nowPlaying = 'Playing', stopped = 'Stopped', streamer = 'Streamer mode', streamerOn = 'Streamer mode (radio muted)',
    volume = 'Volume', addStation = 'Add a station', paste = 'Paste and add', remove = 'Remove', addHint = 'Type a URL in "ACGarage Navi" of the menu',
    noRadio = 'No radio on this server', noPlayer = 'This CSP cannot play audio', badUrl = 'Not an http(s) URL',
    connecting = 'Connecting…', noSound = 'No sound yet, it seems', preset = 'Preset', mine = 'My stations',
    voice = 'Voice guidance', voiceVol = 'Voice volume', radioVol = 'Radio volume', mapMode = 'Map', units = 'Units', cautions = 'Merge and lane cautions',
    chime = 'Guidance chime',
    strip = 'Guidance strip while closed', reset = 'Defaults', on = 'On', off = 'Off', key = 'Key', show = 'Show the navi',
    voiceNone = 'No voice pack (text only)', voiceFailed = 'The voice does not seem to play (the text is shown)',
    voiceCredit = function(c) return 'Voice: ' .. c end,
    search = 'Search', stationName = 'Name', stationUrl = 'URL', add = 'Add', added = 'Added', full = 'No room for more stations',
    copy = 'Copy results', copied = 'Copied', copyLog = 'Written to the CSP log', test = 'Test', run = 'Run',
    scaleM = 'm', scaleKm = 'km',
  }
}
local function tr() return T[lang] or T.ja end

-- What a clip says, for the caption under the guidance panel: everything spoken is also shown. Names (junctions,
-- exits, signs, routes, landmarks) are filled in from the manoeuvre. English is written for reading, not as a
-- translation of the Japanese grammar
local CLIP_TEXT = {
  ja = {
    ['sys.start'] = 'ルート案内を開始します。', ['sys.caution'] = '実際の交通規制に従って走行してください。', ['sys.dest_set'] = '目的地を設定しました。',
    ['sys.searching'] = 'ルートを探索しています。', ['sys.no_route'] = 'ルートが見つかりませんでした。', ['sys.cancel'] = 'ルート案内を中止します。',
    ['sys.end'] = '音声案内を終了します。', ['rr.off'] = 'ルートを外れました。', ['rr.new'] = '新しいルートで案内します。', ['rr.search'] = 'ルートを再探索します。',
    ['ar.soon'] = 'まもなく、目的地付近です。', ['ar.done'] = '目的地周辺です。音声案内を終了します。', ['ar.left'] = '目的地は、左側です。', ['ar.right'] = '目的地は、右側です。',
    ['dist.5km'] = 'およそ5キロ先、', ['dist.3km'] = 'およそ3キロ先、', ['dist.2km'] = 'およそ2キロ先、', ['dist.1km'] = 'およそ1キロ先、',
    ['dist.700m'] = 'およそ700メートル先、', ['dist.500m'] = 'およそ500メートル先、', ['dist.300m'] = 'およそ300メートル先、',
    ['dist.200m'] = 'およそ200メートル先、', ['dist.100m'] = 'およそ100メートル先、', ['dist.soon'] = 'まもなく、', ['dist.ahead'] = 'この先、', ['dist.then'] = 'その先、',
    ['dir.left'] = '左方向です。', ['dir.right'] = '右方向です。', ['dir.left_mid'] = '左方向、', ['dir.right_mid'] = '右方向、',
    ['dir.keep'] = 'そのまま、道なりです。', ['dir.keep_mid'] = 'そのまま、', ['dir.center'] = '中央方向です。',
    ['dir.turn_left'] = '左折です。', ['dir.turn_right'] = '右折です。', ['dir.turn_left_mid'] = '左折、', ['dir.turn_right_mid'] = '右折、',
    ['dir.straight'] = '直進です。', ['dir.straight_mid'] = '直進、', ['dir.bear_left'] = '斜め左方向です。', ['dir.bear_right'] = '斜め右方向です。',
    ['dir.uturn'] = 'Uターンです。', ['br.cross'] = '交差点を、',
    ['br.fork'] = '分岐を、', ['br.jct'] = 'ジャンクションを、', ['br.toward'] = '方面です。', ['br.exit'] = '出口です。', ['br.entrance'] = '入口です。',
    ['br.pa'] = 'パーキングエリアです。',
    ['mg.from_left'] = 'この先、左から合流があります。', ['mg.from_right'] = 'この先、右から合流があります。', ['mg.caution'] = '合流する車にご注意ください。',
    ['mg.join'] = 'この先、本線に合流します。', ['mg.join_left'] = 'この先、左側の本線に合流します。', ['mg.join_right'] = 'この先、右側の本線に合流します。',
    ['mg.soon'] = 'まもなく、合流です。',
    ['ln.reduce'] = 'この先、車線が減少します。', ['ln.reduce_left'] = 'この先、左側の車線が減少します。', ['ln.reduce_right'] = 'この先、右側の車線が減少します。',
    ['tg.ahead'] = 'この先、料金所です。', ['tg.soon'] = 'まもなく、料金所です。', ['st.long'] = 'この先、しばらく道なりです。',
    ['rem.lead'] = '目的地まで、', ['eta.lead'] = '所要時間は、',
  },
  en = {
    ['sys.start'] = 'Guidance starts.', ['sys.caution'] = 'Follow the traffic rules.', ['sys.dest_set'] = 'Destination set.',
    ['sys.searching'] = 'Looking for a route.', ['sys.no_route'] = 'No route found.', ['sys.cancel'] = 'Guidance stopped.',
    ['sys.end'] = 'Guidance ends.', ['rr.off'] = 'You left the route.', ['rr.new'] = 'Guiding on a new route.', ['rr.search'] = 'Looking for a new route.',
    ['ar.soon'] = 'The destination is near.', ['ar.done'] = 'You have arrived. Guidance ends.', ['ar.left'] = 'The destination is on the left.',
    ['ar.right'] = 'The destination is on the right.',
    ['dist.5km'] = 'In about 5 km, ', ['dist.3km'] = 'In about 3 km, ', ['dist.2km'] = 'In about 2 km, ', ['dist.1km'] = 'In about 1 km, ',
    ['dist.700m'] = 'In about 700 m, ', ['dist.500m'] = 'In about 500 m, ', ['dist.300m'] = 'In about 300 m, ',
    ['dist.200m'] = 'In about 200 m, ', ['dist.100m'] = 'In about 100 m, ', ['dist.soon'] = 'Soon, ', ['dist.ahead'] = 'Ahead, ', ['dist.then'] = 'Then, ',
    ['dir.left'] = 'keep left.', ['dir.right'] = 'keep right.', ['dir.left_mid'] = 'keep left: ', ['dir.right_mid'] = 'keep right: ',
    ['dir.keep'] = 'stay on the road.', ['dir.keep_mid'] = 'stay on the road: ', ['dir.center'] = 'take the middle.',
    ['dir.turn_left'] = 'turn left.', ['dir.turn_right'] = 'turn right.', ['dir.turn_left_mid'] = 'turn left: ', ['dir.turn_right_mid'] = 'turn right: ',
    ['dir.straight'] = 'go straight on.', ['dir.straight_mid'] = 'go straight on: ', ['dir.bear_left'] = 'bear left.', ['dir.bear_right'] = 'bear right.',
    ['dir.uturn'] = 'make a U-turn.', ['br.cross'] = 'at the intersection, ',
    ['br.fork'] = 'at the fork, ', ['br.jct'] = 'at the junction, ', ['br.toward'] = '', ['br.exit'] = 'the exit.', ['br.entrance'] = 'the entrance.',
    ['br.pa'] = 'the parking area.',
    ['mg.from_left'] = 'Ahead, traffic joins from the left.', ['mg.from_right'] = 'Ahead, traffic joins from the right.', ['mg.caution'] = 'Mind the joining traffic.',
    ['mg.join'] = 'Ahead, you join the main road.', ['mg.join_left'] = 'Ahead, you join the main road on the left.',
    ['mg.join_right'] = 'Ahead, you join the main road on the right.', ['mg.soon'] = 'Soon, you join.',
    ['ln.reduce'] = 'Ahead, a lane ends.', ['ln.reduce_left'] = 'Ahead, the left lane ends.', ['ln.reduce_right'] = 'Ahead, the right lane ends.',
    ['tg.ahead'] = 'Ahead, a toll gate.', ['tg.soon'] = 'Soon, a toll gate.', ['st.long'] = 'Follow the road for a while.',
    ['rem.lead'] = 'To the destination: ', ['eta.lead'] = 'Time: ',
  }
}

-- The name of a place in the player's language (Japanese first, then English; the other one if only that is there)
local function nameOf(n)
  if type(n) ~= 'table' then return nil end
  if lang == 'en' then return n.en or n.ja or n.group end
  return n.ja or n.en or n.group
end

-- The text of one clip. context: the manoeuvre (name, toward, route) or { landmark = ... }
local function clipText(id, context)
  local fixed = (CLIP_TEXT[lang] or CLIP_TEXT.ja)[id]
  if fixed then return fixed end
  local ja = lang ~= 'en'
  local km = id:match('^rem%.km%.(%d+)$')
  if km then return ja and ('およそ' .. km .. 'キロです。') or ('about ' .. km .. ' km.') end
  local minutes = id:match('^eta%.min%.(%d+)$')
  if minutes then
    if minutes == '60' then return ja and 'およそ1時間です。' or 'about an hour.' end
    return ja and ('およそ' .. minutes .. '分です。') or ('about ' .. minutes .. ' min.')
  end
  context = context or {}
  local prefix = id:match('^(%a+)%.')
  if prefix == 'tw' then
    local key = id:sub(4)
    for _, n in ipairs(context.toward or {}) do
      if n.id == key then return (nameOf(n) or key) .. (ja and '、' or ', ') end
    end
    return key .. (ja and '、' or ', ')
  end
  local name = nameOf(context.name)
  if prefix == 'jct' then return ja and ((name or '') .. 'ジャンクションを、') or ('at ' .. (name or 'the') .. ' junction, ') end
  if prefix == 'cr' then return ja and ((name or '') .. '交差点を、') or ('at ' .. (name or 'the') .. ' intersection, ') end
  if prefix == 'ic' then return ja and ((name or '') .. '出口です。') or ((name or 'the') .. ' exit.') end
  if prefix == 'pa' then return ja and ((name or '') .. 'パーキングエリアです。') or ((name or 'the') .. ' parking area.') end
  if prefix == 'rt' then
    local route = nameOf(context.route)
    return ja and ((route or '') .. 'に入ります。') or ('You are on ' .. (route or 'a new route') .. '.')
  end
  if prefix == 'lm' then
    local landmark = nameOf(context.landmark)
    return ja and ((landmark or '') .. 'まで、') or ('To ' .. (landmark or 'the destination') .. ': ')
  end
  return ''
end

local function clipsText(clips, context)
  local parts = {}
  for i, id in ipairs(clips) do parts[i] = clipText(id, context) end
  local text = table.concat(parts)
  if lang == 'en' then
    -- "keep right: Ginza, Ueno, " -> "keep right: Ginza, Ueno."
    text = text:gsub(', $', '.'):gsub(': $', '.'):gsub(', %.', '.')
    text = text:gsub('^%l', string.upper)
  end
  return text
end

-- Options of the player (CSP storage: kept between sessions) ---------------------------------------------------------

local OPTION_DEFAULTS = {
  open = false, x = -1, y = -1, w = S.winW, mode = 'north', span = 1200, voice = true, voiceVol = 0.8, radioVol = 0.5,
  streamer = false, cautions = true, strip = true, units = 'km', station = '', stations = '', canvas = true, join = true,
  capture = 'flag', runs = 0, chime = true,
}
-- What "reset" in the settings puts back (not the window's place, the stations or the diagnostics' switches)
local RESETTABLE = { 'mode', 'span', 'voice', 'voiceVol', 'radioVol', 'streamer', 'cautions', 'strip', 'units', 'chime' }
local CAPTURES = { flag = true, window = true, off = true }

-- A stored value as the navi can use it: anything unexpected falls back to the default
local function cleanOption(key, value)
  local default = OPTION_DEFAULTS[key]
  if default == nil then return nil end
  if type(default) == 'boolean' then
    if type(value) ~= 'boolean' then return default end
    return value
  end
  if key == 'mode' then return (value == 'north' or value == 'heading') and value or default end
  if key == 'units' then return (value == 'km' or value == 'mi') and value or default end
  if key == 'capture' then return CAPTURES[value] and value or default end
  if type(default) == 'string' then
    if type(value) ~= 'string' then return default end
    return #value > 4000 and value:sub(1, 4000) or value
  end
  value = tonumber(value)
  if not value or value ~= value then return default end
  if key == 'w' then return clamp(math.floor(value + 0.5), S.winMin, S.winMax) end
  if key == 'x' or key == 'y' then return clamp(math.floor(value + 0.5), -1, 8000) end
  if key == 'span' then return clamp(value, 50, 200000) end
  if key == 'voiceVol' or key == 'radioVol' then return math.floor(clamp(value, 0, 1) * 20 + 0.5) / 20 end
  if key == 'runs' then return clamp(math.floor(value), 0, 1e9) end
  return value
end

local opts = {}
for k, v in pairs(OPTION_DEFAULTS) do opts[k] = v end
local stored = nil
if ac.storage then
  local layout = {}
  for k, v in pairs(OPTION_DEFAULTS) do layout[k] = v end
  local ok, s = pcall(ac.storage, layout, 'acgNavi')
  if ok and s then
    stored = s
    for k in pairs(OPTION_DEFAULTS) do
      local okGet, v = pcall(function() return s[k] end)
      if okGet then opts[k] = cleanOption(k, v) end
    end
  end
end

local function setOption(key, value)
  value = cleanOption(key, value)
  if value == nil or opts[key] == value then return end
  opts[key] = value
  if stored then pcall(function() stored[key] = value end) end
end

-- How often the script was started with the stored options: on the diagnostics page it tells whether they persist
setOption('runs', opts.runs + 1)

-- The player's own radio stations: "name<tab>url" lines in one stored string
local Stations = { max = 12 }

function Stations.valid(url)
  return type(url) == 'string' and #url <= 300 and (url:match('^https?://[%w%-%.]+[:/%?]') ~= nil or url:match('^https?://[%w%-%.]+$') ~= nil)
    and not url:find('[%c\t\n]')
end

function Stations.list()
  local list = {}
  for line in opts.stations:gmatch('[^\n]+') do
    local name, url = line:match('^(.-)\t(.+)$')
    if url and Stations.valid(url) and #list < Stations.max then list[#list + 1] = { name = name ~= '' and name or url, url = url, user = true } end
  end
  return list
end

function Stations.save(list)
  local lines = {}
  for i, s in ipairs(list) do lines[i] = utf8cut((s.name or ''):gsub('[%c]', ' '), 60) .. '\t' .. s.url end
  setOption('stations', table.concat(lines, '\n'))
end

-- Adds a station; returns false and the reason when the address is no http(s) URL or the list is full
function Stations.add(name, url)
  url = tostring(url or ''):gsub('^%s+', ''):gsub('%s+$', '')
  if not Stations.valid(url) then return false, 'badUrl' end
  local list = Stations.list()
  for _, s in ipairs(list) do
    if s.url == url then return true end
  end
  if #list >= Stations.max then return false, 'full' end
  name = tostring(name or ''):gsub('^%s+', ''):gsub('%s+$', '')
  list[#list + 1] = { name = name ~= '' and name or url:gsub('^https?://', ''):gsub('[/?].*$', ''), url = url }
  Stations.save(list)
  return true
end

function Stations.remove(url)
  local list = Stations.list()
  for i, s in ipairs(list) do
    if s.url == url then
      table.remove(list, i)
      break
    end
  end
  Stations.save(list)
end

-- The key showing and hiding the window: a control of AC (controls.ini, can be changed in the menu entry), else Alt+N
local toggleKey, toggleShortcut
do
  local keyN = ui.KeyIndex and ui.KeyIndex.N
  if keyN and ac.ControlButton then
    local ok, b = pcall(ac.ControlButton, 'acgarage/Toggle Navi', { keyboard = { key = keyN, alt = true } })
    if ok and b then toggleKey = b end
  end
  if not toggleKey and keyN and ui.shortcut then
    local ok, s = pcall(ui.shortcut, { key = keyN, alt = true })
    if ok and s then toggleShortcut = s end
  end
end

local function togglePressed()
  local uiState = ac.getUI()
  -- Typing in the chat
  if uiState and uiState.wantCaptureKeyboard then return false end
  if toggleKey then return method(toggleKey, 'pressed') == true end
  if toggleShortcut then return try(toggleShortcut) == true end
  return false
end

-- The server over HTTP (the game server's HTTP port, as the server's base script) ----------------------------------------

local Net = { base = nil, headers = {}, hasKey = false, requests = 0, failures = 0 }

do
  local ip = try(ac.getServerIP)
  local port = tonumber(try(ac.getServerPortHTTP))
  if type(ip) == 'string' and ip ~= '' and port and port > 0 then Net.base = 'http://' .. ip .. ':' .. port end
end

-- GET of a path of the server. callback(body or nil, status, headers): body is nil on any failure. auth: with the
-- player's key (the route). The callback runs at most once and its errors stay here
function Net.get(path, auth, callback)
  local function finish(body, status, headers)
    local ok, err = pcall(callback, body, status or 0, headers or {})
    if not ok then logOnce('net:' .. path:match('^[^?]*'), err) end
  end
  if not Net.base or type(web) ~= 'table' or web.get == nil then
    finish(nil, 0)
    return false
  end
  Net.requests = Net.requests + 1
  local done = false
  local ok = pcall(web.get, Net.base .. path, auth and Net.headers or {}, function(err, response)
    if done then return end
    done = true
    local status = type(response) == 'table' and tonumber(response.status) or 0
    if err or status ~= 200 or type(response.body) ~= 'string' then
      Net.failures = Net.failures + 1
      finish(nil, status, type(response) == 'table' and response.headers or nil)
    else
      finish(response.body, status, response.headers)
    end
  end)
  if not ok and not done then
    done = true
    Net.failures = Net.failures + 1
    finish(nil, 0)
  end
  return ok
end

-- A Lua table of the server's answers (format=lua): data only, read without access to anything of the script
function Net.parse(text)
  if type(text) ~= 'string' or text == '' then return nil end
  if type(stringify) == 'table' then
    local parser = stringify.tryParse or stringify.parse
    if parser then
      local ok, value = pcall(parser, text)
      if ok and type(value) == 'table' then return value end
      return nil
    end
  end
  if type(loadstring) == 'function' and type(setfenv) == 'function' then
    local chunk = loadstring('return ' .. text)
    if not chunk then return nil end
    setfenv(chunk, {})
    local ok, value = pcall(chunk)
    if ok and type(value) == 'table' then return value end
  end
  return nil
end

-- What the server offers (/acg/navi/info) -----------------------------------------------------------------------------

local Info = { state = 'none', data = nil, at = -100, tries = 0, landmarks = {}, radio = {}, features = {} }

function Info.apply(data)
  Info.data = data
  Info.state = 'ready'
  Info.features = type(data.features) == 'table' and data.features or {}
  Info.teleport = type(data.teleport) == 'table' and data.teleport or {}
  Info.voice = type(data.voice) == 'table' and data.voice or {}
  Info.chime = type(data.chime) == 'table' and data.chime or {}
  Info.csp = type(data.csp) == 'table' and data.csp or {}
  Info.official = data.official == true
  Info.radio = {}
  for _, s in ipairs(type(data.radio) == 'table' and data.radio or {}) do
    if type(s) == 'table' and Stations.valid(s.url) then Info.radio[#Info.radio + 1] = { name = tostring(s.name or s.url), url = s.url, relay = tonumber(s.relay) } end
  end
  -- Ids of the server are 0-based positions in its lists
  Info.landmarks = {}
  for _, l in ipairs(type(data.landmarks) == 'table' and data.landmarks or {}) do
    local p = type(l) == 'table' and type(l.points) == 'table' and l.points[1]
    local pos = type(p) == 'table' and type(p.pos) == 'table' and p.pos
    if pos and tonumber(pos[1]) and tonumber(pos[3]) then
      Info.landmarks[#Info.landmarks + 1] = {
        id = tonumber(l.id) or (#Info.landmarks), group = tostring(l.group or ''), type = tostring(l.type or 'SP'):upper(),
        ja = l.ja, en = l.en or l.group, clip = l.clip, x = pos[1], y = tonumber(pos[2]) or 0, z = pos[3], slots = #l.points,
      }
    end
  end
end

function Info.request()
  Info.state = 'loading'
  Info.at = now
  Info.tries = Info.tries + 1
  Net.get('/acg/navi/info?format=lua', false, function(body)
    local data = Net.parse(body)
    if not (data and data.enabled ~= false and pcall(Info.apply, data)) then Info.state = 'failed' end
  end)
end

function Info.update()
  -- An answer that never comes is a failure too; a failure is tried again a few times
  if Info.state == 'loading' and now - Info.at > 30 then Info.state = 'failed' end
  if Info.state == 'none' or (Info.state == 'failed' and Info.tries < 5 and now - Info.at > 10) then Info.request() end
end

-- Road graph (/acg/navi/graph) -----------------------------------------------------------------------------------------
-- Lines are whole numbers: the first vertex, then the steps to each next one, times the scale. One digit per vertex
-- says for which zooms it is needed: 2 always, 1 up to a tolerance of 5 m, 0 only for the line as it is.

local Graph = {
  state = 'none', edges = {}, count = 0, nodes = {}, labels = nil, hash = '', scale = 0.5,
  minX = 0, maxX = 0, minZ = 0, maxZ = 0, vertices = 0, version = 0,
  body = nil, bodyAt = 1, pending = nil, pendingAt = 1, stats = { bytes = 0, receiveMs = 0, parseMs = 0, parseMaxMs = 0, lines = 0 },
}

-- x0,y0,z0, dx,dy,dz, ... times scale: the vertices as three lists
function Graph.decodeLine(ints, scale)
  local xs, ys, zs = {}, {}, {}
  local x, y, z, n = 0, 0, 0, 0
  for i = 1, #ints - 2, 3 do
    x, y, z = x + ints[i], y + ints[i + 1], z + ints[i + 2]
    n = n + 1
    xs[n], ys[n], zs[n] = x * scale, y * scale, z * scale
  end
  return xs, ys, zs, n
end

-- The vertices of a line for a level of detail: the positions whose digit is at least the level; the ends always
function Graph.levelIndices(levels, level, n)
  local out = {}
  for i = 1, n do
    local digit = (levels:byte(i) or 48) - 48
    if digit >= level or i == 1 or i == n then out[#out + 1] = i end
  end
  return out
end

-- The level of detail for a zoom (metres a pixel): the coarsest whose tolerance stays under about two pixels
function Graph.levelFor(metresPerPixel)
  if metresPerPixel >= 12 then return 2 end
  if metresPerPixel >= 2.5 then return 1 end
  return 0
end

function Graph.addEdge(raw)
  if type(raw) ~= 'table' or type(raw[6]) ~= 'table' then return end
  local xs, ys, zs, n = Graph.decodeLine(raw[6], Graph.scale)
  if n < 1 then return end
  local levels = type(raw[7]) == 'string' and raw[7] or ''
  local flags = tonumber(raw[4]) or 0
  local e = {
    from = (tonumber(raw[1]) or 0) + 1, to = (tonumber(raw[2]) or 0) + 1, lanes = tonumber(raw[3]) or 1, ramp = flags % 2 == 1,
    surface = math.floor(flags / 4) % 2 == 1,
    length = tonumber(raw[5]) or 0, n = n, x = xs, y = ys, z = zs,
    lod = { [0] = false, Graph.levelIndices(levels, 1, n), Graph.levelIndices(levels, 2, n) },
  }
  local minX, maxX, minZ, maxZ = xs[1], xs[1], zs[1], zs[1]
  for i = 2, n do
    local x, z = xs[i], zs[i]
    if x < minX then minX = x elseif x > maxX then maxX = x end
    if z < minZ then minZ = z elseif z > maxZ then maxZ = z end
  end
  e.minX, e.maxX, e.minZ, e.maxZ = minX, maxX, minZ, maxZ
  if Graph.count == 0 then
    Graph.minX, Graph.maxX, Graph.minZ, Graph.maxZ = minX, maxX, minZ, maxZ
  else
    Graph.minX, Graph.maxX = math.min(Graph.minX, minX), math.max(Graph.maxX, maxX)
    Graph.minZ, Graph.maxZ = math.min(Graph.minZ, minZ), math.max(Graph.maxZ, maxZ)
  end
  Graph.count = Graph.count + 1
  Graph.edges[Graph.count] = e
  Graph.vertices = Graph.vertices + n
  Graph.version = Graph.version + 1
end

function Graph.request(hash)
  Graph.state = 'loading'
  Graph.hash = hash
  Graph.askedAt = now
  local started = clock()
  Net.get('/acg/navi/graph?v=' .. hash .. '&format=lua&parts=1', false, function(body)
    if not body then
      Graph.state = 'failed'
      return
    end
    Graph.stats.bytes = #body
    Graph.stats.receiveMs = (clock() - started) * 1000
    Graph.body, Graph.bodyAt = body, 1
  end)
end

-- One step of reading the answer: a line of it (the head, then lists of edges), then its edges a few at a time, so
-- that no frame waits for the whole map
function Graph.step(budgetEdges)
  if Graph.pending then
    local list, last = Graph.pending, math.min(#Graph.pending, Graph.pendingAt + budgetEdges - 1)
    for i = Graph.pendingAt, last do Graph.addEdge(list[i]) end
    Graph.pendingAt = last + 1
    if last >= #list then Graph.pending = nil end
    return
  end
  local body = Graph.body
  if not body then return end
  local from = Graph.bodyAt
  if from > #body then
    Graph.body = nil
    Graph.state = Graph.count > 0 and 'ready' or 'failed'
    return
  end
  local to = body:find('\n', from, true) or (#body + 1)
  local started = clock()
  local part = Net.parse(body:sub(from, to - 1))
  local took = (clock() - started) * 1000
  Graph.stats.parseMs = Graph.stats.parseMs + took
  Graph.stats.parseMaxMs = math.max(Graph.stats.parseMaxMs, took)
  Graph.stats.lines = Graph.stats.lines + 1
  Graph.bodyAt = to + 1
  if type(part) ~= 'table' then
    Graph.body = nil
    Graph.state = Graph.count > 0 and 'ready' or 'failed'
    return
  end
  if part.nodes then
    -- The head
    Graph.scale = tonumber(part.scale) or 0.5
    Graph.nodes = part.nodes
    Graph.labels = type(part.labels) == 'table' and part.labels or nil
    if type(part.edges) == 'table' then Graph.pending, Graph.pendingAt = part.edges, 1 end
  else
    Graph.pending, Graph.pendingAt = part, 1
  end
end

function Graph.update()
  if Graph.state == 'none' and Info.state == 'ready' then
    local g = type(Info.data.graph) == 'table' and Info.data.graph or {}
    if g.available and type(g.hash) == 'string' and g.hash ~= '' then
      Graph.request(g.hash)
    else
      Graph.state = 'absent'
    end
  elseif Graph.state == 'loading' then
    if not Graph.body and not Graph.pending and now - Graph.askedAt > 60 then
      Graph.state = 'failed'
    else
      Graph.step(60)
    end
  end
end

-- Geometry -------------------------------------------------------------------------------------------------------------

local Geo = {}

-- The place on a line (lists xs, zs and the distances ds along it) nearest to x, z between the vertices iFrom and iTo.
-- Returns the distance along the line, how far off it is (in x/z), and the vertex before that place
function Geo.project(xs, zs, ds, x, z, iFrom, iTo)
  local best, bestS, bestI = math.huge, 0, iFrom
  for i = iFrom, iTo - 1 do
    local ax, az = xs[i], zs[i]
    local bx, bz = xs[i + 1] - ax, zs[i + 1] - az
    local len2 = bx * bx + bz * bz
    local t = len2 > 1e-9 and clamp(((x - ax) * bx + (z - az) * bz) / len2, 0, 1) or 0
    local dx, dz = x - (ax + bx * t), z - (az + bz * t)
    local d2 = dx * dx + dz * dz
    if d2 < best then
      best, bestS, bestI = d2, ds[i] + (ds[i + 1] - ds[i]) * t, i
    end
  end
  return bestS, math.sqrt(best), bestI
end

-- The vertex of a line at or before a distance along it (binary search)
function Geo.indexAt(ds, n, s)
  local lo, hi = 1, n - 1
  while lo < hi do
    local mid = math.floor((lo + hi + 1) / 2)
    if ds[mid] <= s then lo = mid else hi = mid - 1 end
  end
  return math.max(1, lo)
end

-- Position on a line at a distance along it
function Geo.at(xs, ys, zs, ds, n, s)
  if n <= 1 or s <= 0 then return xs[1], ys[1], zs[1], 1 end
  if s >= ds[n] then return xs[n], ys[n], zs[n], n - 1 end
  local i = Geo.indexAt(ds, n, s)
  local span = ds[i + 1] - ds[i]
  local t = span > 1e-6 and (s - ds[i]) / span or 0
  return xs[i] + (xs[i + 1] - xs[i]) * t, ys[i] + (ys[i + 1] - ys[i]) * t, zs[i] + (zs[i + 1] - zs[i]) * t, i
end

-- The edge of the graph nearest to a position within maxMeters (and maxHeight, for roads above each other):
-- its index, how far it is, and the vertex before the nearest place
function Graph.nearestEdge(x, y, z, maxMeters, maxHeight, skip)
  local best, bestEdge, bestI = maxMeters, nil, 1
  for index = 1, Graph.count do
    local e = Graph.edges[index]
    if x >= e.minX - best and x <= e.maxX + best and z >= e.minZ - best and z <= e.maxZ + best and not (skip and skip[index]) then
      local xs, zs = e.x, e.z
      for i = 1, e.n - 1 do
        local ax, az = xs[i], zs[i]
        local bx, bz = xs[i + 1] - ax, zs[i + 1] - az
        local len2 = bx * bx + bz * bz
        local t = len2 > 1e-9 and clamp(((x - ax) * bx + (z - az) * bz) / len2, 0, 1) or 0
        local dx, dz = x - (ax + bx * t), z - (az + bz * t)
        local d = math.sqrt(dx * dx + dz * dz)
        if d < best and (not maxHeight or math.abs(e.y[i] + (e.y[i + 1] - e.y[i]) * t - y) <= maxHeight) then
          best, bestEdge, bestI = d, index, i
        end
      end
    end
  end
  return bestEdge, best, bestI
end

-- Drawing helpers (the HUD's) --------------------------------------------------------------------------------------------

local D = { sc = 1, shadows = false, fonts = {}, tmp = vec2(), tmp2 = vec2() }
local CF = ui.CornerFlags or {}

function D.px(v) return v * D.sc end

function D.font(name, weight)
  local key = name .. '|' .. (weight or '')
  local f = D.fonts[key]
  if f then return f end
  f = weight and (name .. ';Weight=' .. weight) or name
  D.fonts[key] = f
  return f
end

-- Text font: Japanese gets a Japanese face; numbers always the number face. A text with Japanese in it gets the
-- Japanese face whatever the language (names of places on an English HUD)
function D.fText(weight) return D.font(lang == 'ja' and S.fontJa or S.fontText, weight) end
function D.fNum(weight) return D.font(S.fontNum, weight or 'SemiBold') end
function D.fFor(str, weight)
  if lang ~= 'ja' and str:find('[\227-\233]') then return D.font(S.fontJa, weight) end
  return D.fText(weight)
end

-- The font in force is counted, so that a frame that fails half way leaves none behind for whatever is drawn next
D.fontDepth = 0
local function pushFont(font)
  ui.pushDWriteFont(font)
  D.fontDepth = D.fontDepth + 1
end
local function popFont()
  ui.popDWriteFont()
  D.fontDepth = D.fontDepth - 1
end

function D.measure(str, size, font)
  pushFont(font)
  local v = ui.measureDWriteText(str, D.px(size))
  popFont()
  return v.x
end

-- Text on a baseline, x at its start (align -1 or nil), centre (0) or end (1). Returns its width
function D.text(str, size, x, baseline, color, font, align)
  pushFont(font)
  local w = (align == 1 or align == 0) and ui.measureDWriteText(str, D.px(size)).x or 0
  local x1 = align == 1 and x - w or align == 0 and x - w / 2 or x
  local y1 = baseline - D.px(size) * S.ascent
  if D.shadows then ui.dwriteDrawText(str, D.px(size), vec2(x1, y1 + D.px(1)), fade(S.shadow, color.mult)) end
  ui.dwriteDrawText(str, D.px(size), vec2(x1, y1), color)
  popFont()
  return w
end

-- Text on a baseline cut at maxX (names, long sentences)
function D.clip(str, size, x, baseline, maxX, color, font)
  if maxX - x < 2 then return end
  pushFont(font)
  local y1 = baseline - D.px(size) * S.ascent
  ui.dwriteDrawTextClipped(str, D.px(size), vec2(x, y1), vec2(maxX, y1 + D.px(size) * 1.5), -1, -1, false, color)
  popFont()
end

-- The size that fits the text in a width in pixels (not below the smallest size)
function D.fit(str, size, font, width)
  local w = D.measure(str, size, font)
  if w <= width then return size end
  return math.max(S.sizeMin, size * width / w)
end

function D.rect(x1, y1, x2, y2, color, radius, flags)
  if x2 - x1 < 0.5 or y2 - y1 < 0.5 then return end
  ui.drawRectFilled(vec2(x1, y1), vec2(x2, y2), color, radius or 0, flags)
end

function D.frame(x1, y1, x2, y2, color, radius, thickness)
  ui.drawRect(vec2(x1, y1), vec2(x2, y2), color, radius or 0, CF.All, thickness or math.max(1, D.px(1)))
end

function D.circle(cx, cy, r, color)
  ui.drawRectFilled(vec2(cx - r, cy - r), vec2(cx + r, cy + r), color, r)
end

function D.line(x1, y1, x2, y2, color, thickness)
  ui.drawLine(vec2(x1, y1), vec2(x2, y2), color, thickness or 1)
end

function D.triangle(ax, ay, bx, by, cx, cy, color)
  if ui.drawTriangleFilled then
    ui.drawTriangleFilled(vec2(ax, ay), vec2(bx, by), vec2(cx, cy), color)
  else
    ui.pathLineTo(vec2(ax, ay))
    ui.pathLineTo(vec2(bx, by))
    ui.pathLineTo(vec2(cx, cy))
    ui.pathFillConvex(color)
  end
end

-- A line through points given as x1, y1, x2, y2, ...
function D.polyline(points, color, thickness)
  local tmp = D.tmp
  for i = 1, #points - 1, 2 do
    tmp.x, tmp.y = points[i], points[i + 1]
    ui.pathLineTo(tmp)
  end
  ui.pathStroke(color, false, thickness)
end

-- A filled bar with a part of it filled in another colour (volume)
function D.bar(x1, y1, x2, y2, frac, color)
  local r = (y2 - y1) / 2
  D.rect(x1, y1, x2, y2, S.track, r)
  frac = clamp(frac, 0, 1)
  if frac > 0.001 then D.rect(x1, y1, x1 + math.max(y2 - y1, (x2 - x1) * frac), y2, color, r) end
end

-- Clipping: without ui.pushClipRect nothing is clipped, and the map then only draws what lies wholly inside it
D.canClip = ui.pushClipRect ~= nil and ui.popClipRect ~= nil
function D.pushClip(x1, y1, x2, y2)
  if D.canClip then ui.pushClipRect(vec2(x1, y1), vec2(x2, y2), true) end
end
function D.popClip()
  if D.canClip then ui.popClipRect() end
end

-- Map view -------------------------------------------------------------------------------------------------------------
-- A world position (x, z) goes to the screen by scaling around the view's centre and turning by the view's angle:
-- 0 with north up, the car's heading with heading up, so that the way the car faces points up the screen.

local Map = {
  cx = 0, cz = 0, span = opts.span, follow = true, angle = 0, cos = 1, sin = 0, ppm = 1, sx = 0, sy = 0,
  x1 = 0, y1 = 0, x2 = 1, y2 = 1, carX = 0, carY = 0, carZ = 0, carAngle = 0, carSpeed = 0, hasCar = false,
  minSpan = 50, drawMs = 0, drawn = 0,
}

-- The angle of a direction on the map: 0 pointing north (-z), growing clockwise (east is +x)
function Map.angleOf(dx, dz) return math.atan2(dx, -dz) end

function Map.toScreen(x, z)
  local dx, dy = (x - Map.cx) * Map.ppm, (z - Map.cz) * Map.ppm
  return Map.sx + dx * Map.cos + dy * Map.sin, Map.sy - dx * Map.sin + dy * Map.cos
end

function Map.toWorld(px, py)
  local X, Y = px - Map.sx, py - Map.sy
  return Map.cx + (X * Map.cos - Y * Map.sin) / Map.ppm, Map.cz + (X * Map.sin + Y * Map.cos) / Map.ppm
end

-- The widest view: the whole road map with a margin; 200 km without one
function Map.maxSpan()
  if Graph.count == 0 then return 200000 end
  local w, h = Map.x2 - Map.x1, Map.y2 - Map.y1
  local aspect = h > 1 and w / h or 16 / 9
  return math.max(Map.minSpan * 2, math.max(Graph.maxX - Graph.minX, (Graph.maxZ - Graph.minZ) * aspect) * 1.25)
end

function Map.setSpan(span)
  Map.span = clamp(span, Map.minSpan, Map.maxSpan())
  setOption('span', Map.span)
end

-- Reads the player's car: position, heading, speed
function Map.readCar()
  local car = ac.getCar and ac.getCar(0)
  if not car or not car.position then
    Map.hasCar = false
    return
  end
  Map.hasCar = true
  Map.carX, Map.carY, Map.carZ = car.position.x, car.position.y, car.position.z
  local look = car.look
  if look and (look.x ~= 0 or look.z ~= 0) then
    Map.lookX, Map.lookZ = look.x, look.z
    Map.carAngle = Map.angleOf(look.x, look.z)
  end
  Map.carSpeed = (tonumber(car.speedKmh) or 0) / 3.6
end

-- Lays the view into the map area of the window: scale, anchor, angle; the centre from the car while following.
-- With heading up the car sits below the middle, so more of the road ahead is seen. freeTop and freeBottom: the
-- part of the area nothing lies over (the guidance panel, the route's bar): the car is kept in there
function Map.place(x1, y1, x2, y2, freeTop, freeBottom)
  Map.x1, Map.y1, Map.x2, Map.y2 = x1, y1, x2, y2
  Map.freeTop, Map.freeBottom = freeTop or y1, freeBottom or y2
  local w = math.max(1, x2 - x1)
  local h = math.max(1, Map.freeBottom - Map.freeTop)
  Map.span = clamp(Map.span, Map.minSpan, Map.maxSpan())
  Map.ppm = w / Map.span
  local headingUp = opts.mode == 'heading'
  Map.angle = headingUp and Map.carAngle or 0
  Map.cos, Map.sin = math.cos(Map.angle), math.sin(Map.angle)
  Map.sx = x1 + w / 2
  Map.sy = Map.freeTop + h * ((headingUp and Map.follow) and 0.68 or 0.5)
  if Map.follow and Map.hasCar then
    Map.cx, Map.cz = Map.carX, Map.carZ
  elseif Map.follow and Graph.count > 0 then
    Map.cx, Map.cz = (Graph.minX + Graph.maxX) / 2, (Graph.minZ + Graph.maxZ) / 2
  end
end

-- Zooms by a factor (above 1: closer), keeping the place under the pointer where it is when the view was moved by hand
function Map.zoom(factor, px, py)
  local wx, wz
  if not Map.follow and px then wx, wz = Map.toWorld(px, py) end
  local before = Map.span
  Map.setSpan(Map.span / factor)
  if Map.span == before then return end
  Map.ppm = math.max(1, Map.x2 - Map.x1) / Map.span
  if wx then
    local nx, ny = Map.toScreen(wx, wz)
    Map.pan(px - nx, py - ny)
  end
end

-- Moves the view by pixels of the screen (dragging); the view stops following the car
function Map.pan(dx, dy)
  if Map.follow and opts.mode == 'heading' then
    -- The anchor goes back to the middle of the area: keep what is shown where it is
    local middle = ((Map.freeTop or Map.y1) + (Map.freeBottom or Map.y2)) / 2
    local wx, wz = Map.toWorld(Map.sx, middle)
    Map.cx, Map.cz = wx, wz
    Map.sy = middle
  end
  Map.follow = false
  Map.cx = Map.cx - (dx * Map.cos - dy * Map.sin) / Map.ppm
  Map.cz = Map.cz - (dx * Map.sin + dy * Map.cos) / Map.ppm
end

function Map.recentre()
  Map.follow = true
end

-- A round length for the scale bar that is at most maxPixels long: metres and pixels
function Map.scaleBar(maxPixels)
  local metres = maxPixels / Map.ppm
  local pow = 10 ^ math.floor(math.log10(math.max(metres, 1e-6)))
  local lead = metres / pow
  local nice = (lead >= 5 and 5 or lead >= 2 and 2 or 1) * pow
  return nice, nice * Map.ppm
end

-- Roads ----------------------------------------------------------------------------------------------------------------

local Roads = { tf = { cx = 0, cz = 0, ppm = 1, cos = 1, sin = 0, sx = 0, sy = 0 } }

-- Strokes the edges of the graph that touch a rectangle of the world (wx1..wx2, wz1..wz2) through a transformation
-- tf (as the view's). inside: only edges wholly inside it (when nothing clips the drawing). Returns the vertices drawn
function Roads.draw(tf, level, wx1, wz1, wx2, wz2, inside)
  local cx, cz, ppm, cos, sin, sx, sy = tf.cx, tf.cz, tf.ppm, tf.cos, tf.sin, tf.sx, tf.sy
  local tmp = D.tmp
  local lineTo, stroke = ui.pathLineTo, ui.pathStroke
  local drawn = 0
  -- Wide roads get a dark edge when there is room for it; the ramps and streets first so the expressways lie over them
  for pass = 1, 2 do
    for index = 1, Graph.count do
      local e = Graph.edges[index]
      local isRamp = e.ramp or e.lanes <= 1 or e.surface
      local visible
      if inside then
        visible = e.minX >= wx1 and e.maxX <= wx2 and e.minZ >= wz1 and e.maxZ <= wz2
      else
        visible = e.maxX >= wx1 and e.minX <= wx2 and e.maxZ >= wz1 and e.minZ <= wz2
      end
      if visible and (pass == 1) == isRamp then
        local width = clamp(e.lanes * 3.3 * ppm, isRamp and 1.3 or 2, 14)
        local xs, zs = e.x, e.z
        local indices = level > 0 and e.lod[level] or nil
        local count = indices and #indices or e.n
        for layer = (width >= 4.5 and 1 or 2), 2 do
          for k = 1, count do
            local i = indices and indices[k] or k
            local dx, dy = (xs[i] - cx) * ppm, (zs[i] - cz) * ppm
            tmp.x, tmp.y = sx + dx * cos + dy * sin, sy - dx * sin + dy * cos
            lineTo(tmp)
          end
          if layer == 1 then
            stroke(S.roadEdge, false, width + 2)
          else
            stroke(isRamp and S.roadRamp or S.road, false, width)
          end
          drawn = drawn + count
        end
      end
    end
  end
  return drawn
end

-- A part of a line (lists of x and z) through the view, leaving out vertices closer than a pixel and a half to the one
-- before and breaking where it leaves the map area
function Roads.polyline(xs, zs, iFrom, iTo, color, thickness, firstX, firstZ)
  local tmp = D.tmp
  local x1, y1, x2, y2 = Map.x1 - 40, Map.y1 - 40, Map.x2 + 40, Map.y2 + 40
  local lastX, lastY, open = nil, nil, false
  local pending = false
  local function point(px, py, force)
    local inView = px >= x1 and px <= x2 and py >= y1 and py <= y2
    if not inView and not open then
      lastX, lastY, pending = px, py, true
      return
    end
    if not open then
      -- Coming into view: the point before, so the line starts at the edge
      if pending then
        tmp.x, tmp.y = lastX, lastY
        ui.pathLineTo(tmp)
      end
      open = true
    elseif not force and inView and math.abs(px - lastX) + math.abs(py - lastY) < 1.5 then
      return
    end
    tmp.x, tmp.y = px, py
    ui.pathLineTo(tmp)
    lastX, lastY, pending = px, py, false
    if not inView then
      ui.pathStroke(color, false, thickness)
      open, pending = false, true
    end
  end
  if firstX then
    local px, py = Map.toScreen(firstX, firstZ)
    point(px, py, true)
  end
  for i = iFrom, iTo do
    local px, py = Map.toScreen(xs[i], zs[i])
    point(px, py, i == iTo)
  end
  if open then ui.pathStroke(color, false, thickness) end
end

-- The roads kept in a texture: drawn north up into a square a good deal wider than the map area, drawn again only
-- when the zoom changes, the map got more roads, or the view leaves the square. Each frame then costs one image
local Canvas = {
  usable = ui.ExtraCanvas ~= nil and ui.drawImage ~= nil, tex = nil, size = 0, cx = 0, cz = 0, ppm = 0, level = -1, version = -1,
  renders = 0, at = -100, failed = false,
}

function Canvas.active() return opts.canvas and Canvas.usable and not Canvas.failed end

function Canvas.render(size, cx, cz, level)
  if not Canvas.tex or Canvas.size ~= size then
    if Canvas.tex then method(Canvas.tex, 'dispose') end
    local ok, tex = pcall(ui.ExtraCanvas, vec2(size, size), 1)
    if not ok or not tex then
      Canvas.failed = true
      logOnce('canvas', 'no canvas, the roads are drawn directly: ' .. tostring(tex))
      return false
    end
    Canvas.tex, Canvas.size = tex, size
  end
  local tf = Roads.tf
  tf.cx, tf.cz, tf.ppm, tf.cos, tf.sin, tf.sx, tf.sy = cx, cz, Map.ppm, 1, 0, size / 2, size / 2
  local half = size / 2 / Map.ppm
  local ok, err = pcall(function()
    Canvas.tex:clear(rgbm(0, 0, 0, 0))
    Canvas.tex:update(function() Roads.draw(tf, level, cx - half, cz - half, cx + half, cz + half, false) end)
  end)
  if not ok then
    Canvas.failed = true
    logOnce('canvas', 'the canvas can not be drawn, the roads are drawn directly: ' .. tostring(err))
    return false
  end
  Canvas.cx, Canvas.cz, Canvas.ppm, Canvas.level, Canvas.version = cx, cz, Map.ppm, level, Graph.version
  Canvas.renders = Canvas.renders + 1
  Canvas.at = now
  return true
end

-- Draws the roads of the view from the texture. false when that can't be done (the caller draws them directly)
function Canvas.draw(level)
  if not Canvas.active() then return false end
  if Map.angle ~= 0 and not ui.drawImageQuad then return false end
  local w, h = Map.x2 - Map.x1, Map.y2 - Map.y1
  local diag = math.sqrt(w * w + h * h)
  local size = clamp(math.ceil(diag * 1.6 / 64) * 64, 256, 2048)
  -- A map area too large for a texture with room around it (a big window on a 4K screen): drawn directly
  if size < diag * 1.2 then return false end
  -- The middle of the map area in the world, and how far it is from the middle of the square
  local mx, mz = Map.toWorld((Map.x1 + Map.x2) / 2, (Map.y1 + Map.y2) / 2)
  local margin = (size - diag) / 2
  local stale = not Canvas.tex or Canvas.size ~= size or Canvas.level ~= level or math.abs(Canvas.ppm - Map.ppm) > Map.ppm * 1e-6
  if not stale then
    local off = math.max(math.abs(mx - Canvas.cx), math.abs(mz - Canvas.cz)) * Map.ppm
    stale = off > margin
  end
  -- While the map still loads, new roads show a few times a second
  if not stale and Canvas.version ~= Graph.version and now - Canvas.at > 0.3 then stale = true end
  if stale and not Canvas.render(size, mx, mz, level) then return false end

  local half = Canvas.size / 2 / Canvas.ppm
  local ax, ay = Map.toScreen(Canvas.cx - half, Canvas.cz - half)
  if Map.angle == 0 then
    local bx, by = Map.toScreen(Canvas.cx + half, Canvas.cz + half)
    ui.drawImage(Canvas.tex, vec2(ax, ay), vec2(bx, by))
  else
    local bx, by = Map.toScreen(Canvas.cx + half, Canvas.cz - half)
    local cx, cy = Map.toScreen(Canvas.cx + half, Canvas.cz + half)
    local dx, dy = Map.toScreen(Canvas.cx - half, Canvas.cz + half)
    ui.drawImageQuad(Canvas.tex, vec2(ax, ay), vec2(bx, by), vec2(cx, cy), vec2(dx, dy))
  end
  return true
end

-- The roads of the view, from the texture or directly
function Roads.drawView()
  local started = clock()
  local level = Graph.levelFor(1 / Map.ppm)
  local drawn = 0
  if not Canvas.draw(level) then
    -- The corners of the map area in the world: with a turned view its bounding box
    local ax, az = Map.toWorld(Map.x1, Map.y1)
    local bx, bz = Map.toWorld(Map.x2, Map.y1)
    local cx, cz = Map.toWorld(Map.x2, Map.y2)
    local dx, dz = Map.toWorld(Map.x1, Map.y2)
    local tf = Roads.tf
    tf.cx, tf.cz, tf.ppm, tf.cos, tf.sin, tf.sx, tf.sy = Map.cx, Map.cz, Map.ppm, Map.cos, Map.sin, Map.sx, Map.sy
    local inside = not D.canClip
    if inside and Map.angle ~= 0 then
      -- Nothing clips: only what lies inside the circle that fits the area
      local mx, mz = Map.toWorld((Map.x1 + Map.x2) / 2, (Map.y1 + Map.y2) / 2)
      local r = math.min(Map.x2 - Map.x1, Map.y2 - Map.y1) / 2 / Map.ppm * 0.7
      drawn = Roads.draw(tf, level, mx - r, mz - r, mx + r, mz + r, true)
    else
      drawn = Roads.draw(tf, level, math.min(ax, bx, cx, dx), math.min(az, bz, cz, dz), math.max(ax, bx, cx, dx), math.max(az, bz, cz, dz), inside)
    end
  end
  Map.drawn = drawn
  -- Smoothed cost of the roads, for the diagnostics page (canvas against direct drawing)
  Map.drawMs = Map.drawMs + ((clock() - started) * 1000 - Map.drawMs) * 0.1
end

-- Voice ----------------------------------------------------------------------------------------------------------------
-- A prompt is a list of clip ids of the server's voice pack. With a pack it is played with ui.MediaPlayer: as one file
-- the server joins (/acg/navi/say/<pack>/<ids>.mp3), or clip by clip with two players, the second one loading the next
-- clip while the first plays. Without a pack, with the voice off, or when a clip is missing and the prompt's fallback
-- too, the prompt is only shown: its text is the caption under the guidance panel either way. Prompts never overlap:
-- they wait in a short queue, a prompt that would come too late is dropped, an urgent one stops what is playing.

-- The chime: the tone before a guidance sentence (the "ポーン" of a car navi). The server makes it, so it is the same
-- with any pack and with none. It has a player of its own (the voice's two load the sentence meanwhile); the sentence
-- starts when the tone has died away (Info.chime.lead), and the radio is down from the tone on.

local Chime = { player = nil, loaded = nil, played = 0 }

function Chime.url()
  local c = Info.chime
  if type(c) ~= 'table' or type(c.url) ~= 'string' or not c.url:match('^/acg/navi/[%w%._%-/]+$') then return nil end
  return Net.base .. c.url .. (c.rev and ('?r=' .. tostring(c.rev)) or '')
end

function Chime.usable() return opts.voice and opts.chime and ui.MediaPlayer ~= nil and Chime.player ~= false and Chime.url() ~= nil end

-- Seconds from the tone to the sentence
function Chime.lead() return clamp((tonumber(Info.chime and Info.chime.lead) or 1000) / 1000, 0, 3) end

function Chime.get()
  if Chime.player == nil then
    local ok, created = pcall(ui.MediaPlayer)
    Chime.player = ok and created or false
    if not Chime.player then logOnce('chime', 'no media player for the chime: ' .. tostring(created)) end
  end
  return Chime.player or nil
end

-- Loaded once, played from its start each time
function Chime.preload()
  if not Chime.usable() then return end
  local player, url = Chime.get(), Chime.url()
  if player and Chime.loaded ~= url then
    method(player, 'setSource', url)
    Chime.loaded = url
  end
end

function Chime.play()
  if not Chime.usable() then return false end
  Chime.preload()
  local player = Chime.get()
  if not player then return false end
  method(player, 'setCurrentTime', 0)
  method(player, 'setVolume', opts.voiceVol)
  method(player, 'play')
  Chime.played = Chime.played + 1
  return true
end

function Chime.stop()
  if Chime.player then method(Chime.player, 'pause') end
end

-- The navi switched itself off: the player lets go of the file
function Chime.release()
  Chime.stop()
  if Chime.player then method(Chime.player, 'setSource', nil) end
  Chime.loaded = nil
end

local Voice = {
  state = 'none', clips = nil, pack = nil, rev = '', format = 'mp3', queue = {}, current = nil, lastEnd = -100,
  players = {}, loaded = {}, active = 1, speaking = false, failures = 0, suspect = false, history = {}, played = 0,
  caption = nil, captionAt = -100, captionUntil = -100, latencyMs = nil, askedAt = -100,
}

function Voice.note(p, event)
  local h = Voice.history
  h[#h + 1] = { t = now, event = event, clips = p.clips, spoken = p.spoken, text = p.text, tag = p.tag }
  if #h > 60 then table.remove(h, 1) end
end

function Voice.update()
  if Voice.state == 'loading' and now - Voice.askedAt > 30 then Voice.state = 'failed' end
  if Voice.state == 'ready' and not Voice.warmed and opts.voice then
    -- The first media player makes Windows load its media library, which can take a moment: now, not at the
    -- first prompt
    Voice.warmed = true
    Voice.player(1)
  end
  -- The chime is there with a pack and without one
  if Info.state == 'ready' and not Chime.loaded and Chime.usable() then Chime.preload() end
  if Voice.state ~= 'none' or Info.state ~= 'ready' then return end
  local v = Info.voice
  if not (v.available and type(v.pack) == 'string' and v.pack:match('^[%w%._%-]+$')) or not ui.MediaPlayer then
    Voice.state = 'absent'
    return
  end
  Voice.state, Voice.askedAt = 'loading', now
  Voice.pack, Voice.rev, Voice.format = v.pack, tostring(v.rev or ''), v.format == 'wav' and 'wav' or 'mp3'
  Net.get('/acg/navi/voice/' .. v.pack .. '/manifest.json?format=lua&r=' .. Voice.rev, false, function(body)
    local manifest = Net.parse(body)
    if manifest and type(manifest.clips) == 'table' then
      Voice.clips = manifest.clips
      Voice.state = 'ready'
    else
      Voice.state = 'failed'
    end
  end)
end

function Voice.canSpeak() return Voice.state == 'ready' and opts.voice end

function Voice.has(list)
  if not Voice.clips or #list == 0 then return false end
  for _, id in ipairs(list) do
    if Voice.clips[id] == nil then return false end
  end
  return true
end

-- What of a prompt the pack can say: the sentence, else its fallback, else nothing
function Voice.resolve(clips, fallback)
  if Voice.has(clips) then return clips end
  if fallback and Voice.has(fallback) then return fallback end
  return nil
end

function Voice.seconds(list)
  local ms = 0
  for _, id in ipairs(list) do
    local length = tonumber(Voice.clips and Voice.clips[id]) or 0
    ms = ms + (length > 0 and length or 1000)
  end
  return ms / 1000
end

-- The addresses to play for a list of clips, with the seconds of each: one joined file, or the clips one by one
function Voice.urls(list)
  local v = Info.voice or {}
  local rev = Voice.rev ~= '' and ('?r=' .. Voice.rev) or ''
  local own = type(v.url) ~= 'string' or v.url == ''
  if own and v.say and opts.join and #list <= (tonumber(v.maxClips) or 12) then
    return { Net.base .. '/acg/navi/say/' .. Voice.pack .. '/' .. table.concat(list, ',') .. '.' .. Voice.format .. rev }, { Voice.seconds(list) }
  end
  local base = own and (Net.base .. '/acg/navi/voice') or v.url
  local urls, seconds = {}, {}
  for i, id in ipairs(list) do
    urls[i] = base .. '/' .. Voice.pack .. '/clips/' .. id .. '.' .. Voice.format .. rev
    seconds[i] = Voice.seconds({ id })
  end
  return urls, seconds
end

function Voice.player(index)
  local p = Voice.players[index]
  if p ~= nil then return p or nil end
  local ok, created = pcall(ui.MediaPlayer)
  if not ok or not created then
    Voice.players[index] = false
    logOnce('voice', 'no media player: ' .. tostring(created))
    return nil
  end
  Voice.players[index] = created
  return created
end

-- Loads an address into the player that is not playing, so that it starts at once when its turn comes
function Voice.preload(url)
  if not Voice.canSpeak() or not ui.MediaPlayer then return end
  local index = Voice.current and (3 - Voice.active) or Voice.active
  if Voice.loaded[index] == url then return end
  local player = Voice.player(index)
  if not player then return end
  method(player, 'setSource', url)
  Voice.loaded[index] = url
end

-- The guidance knows a few seconds ahead what it will say: the file is asked for then
function Voice.prepare(clips, fallback)
  if not Voice.canSpeak() then return end
  local list = Voice.resolve(clips, fallback)
  if not list then return end
  local urls = Voice.urls(list)
  Voice.preload(urls[1])
end

-- Queues a prompt: { clips, fallback, context (for the text), urgent, expires (it must start by then), gap (seconds
-- after the prompt before it), chime (the tone first: a guidance sentence), tag }. Returns the prompt
function Voice.say(p)
  p.text = p.text or clipsText(p.clips, p.context)
  p.spoken = Voice.canSpeak() and Voice.resolve(p.clips, p.fallback) or nil
  if p.spoken and p.spoken ~= p.clips then p.text = clipsText(p.spoken, p.context) end
  -- Shown only: long enough to read
  p.seconds = p.spoken and Voice.seconds(p.spoken) or clamp(#p.text * (lang == 'ja' and 0.07 or 0.05), 2.5, 6)
  if p.urgent then
    Voice.stopCurrent()
    for i = #Voice.queue, 1, -1 do
      Voice.note(Voice.queue[i], 'dropped')
      Voice.queue[i] = nil
    end
  end
  if #Voice.queue >= 5 then Voice.note(table.remove(Voice.queue, 1), 'dropped') end
  Voice.queue[#Voice.queue + 1] = p
  Voice.note(p, 'queued')
  if p.spoken then
    p.urls, p.partSeconds = Voice.urls(p.spoken)
    if #Voice.queue == 1 then Voice.preload(p.urls[1]) end
  end
  return p
end

function Voice.playPart(p, index)
  local url = p.urls[index]
  -- The player that has the file already, if one does
  if Voice.loaded[Voice.active] ~= url and Voice.loaded[3 - Voice.active] == url then Voice.active = 3 - Voice.active end
  local player = Voice.player(Voice.active)
  if not player then
    -- Nothing to play with: the prompt is shown for its time
    p.spoken, p.urls = nil, nil
    return
  end
  p.part, p.partAt, p.heardAt, p.playClock = index, now, nil, clock()
  if Voice.loaded[Voice.active] ~= url then
    method(player, 'setSource', url)
    Voice.loaded[Voice.active] = url
  end
  p.volume = opts.voiceVol
  method(player, 'setVolume', p.volume)
  method(player, 'play')
  -- The next clip, or the next prompt, loads meanwhile
  local nextUrl = p.urls[index + 1] or (Voice.queue[1] and Voice.queue[1].urls and Voice.queue[1].urls[1])
  if nextUrl then Voice.preload(nextUrl) end
end

function Voice.start(p)
  Voice.current = p
  p.startedAt = now
  Voice.caption, Voice.captionAt = p.text, now
  Voice.note(p, 'started')
  -- The tone first, then the sentence when it has died away (one that would start too late goes without it)
  local lead = p.chime and not p.noChime and Chime.lead() or 0
  if lead > 0 and Chime.play() then Voice.note(p, 'chime') else lead = 0 end
  p.lead, p.sayAt = lead, now + lead
  if p.spoken and lead == 0 then Voice.playPart(p, 1) end
  Voice.speaking = p.spoken ~= nil or lead > 0
end

function Voice.finish(event)
  local p = Voice.current
  if not p then return end
  Voice.current, Voice.speaking = nil, false
  Voice.lastEnd = now
  Voice.captionUntil = now + 1.2
  if p.spoken then Voice.played = Voice.played + 1 end
  Voice.note(p, event or 'done')
end

function Voice.stopCurrent()
  local p = Voice.current
  if not p then return end
  if now < (p.sayAt or 0) then Chime.stop() end
  if p.spoken and p.part then
    method(Voice.players[Voice.active] or nil, 'pause')
    -- The player holds half a sentence: it is loaded again before it is used
    Voice.loaded[Voice.active] = nil
  end
  Voice.finish('interrupted')
  Voice.lastEnd = -100
end

-- Stops everything (guidance ended, voice switched off)
function Voice.clear()
  Voice.stopCurrent()
  for i = #Voice.queue, 1, -1 do Voice.queue[i] = nil end
end

function Voice.tick()
  local p = Voice.current
  -- After the chime: the sentence
  if p and p.spoken and not p.part and now >= p.sayAt then Voice.playPart(p, 1) end
  if p then Voice.speaking = p.spoken ~= nil or now < p.sayAt end
  if p and now < p.sayAt then
    -- The chime sounds
    if p.volume ~= opts.voiceVol then
      p.volume = opts.voiceVol
      method(Chime.player or nil, 'setVolume', p.volume)
    end
  elseif p and p.spoken then
    -- A part is over when its length (the manifest's) has passed since it began to sound. What the player says
    -- about itself is only used to tell when that was: its "ended" may still be the file before
    local player = Voice.players[Voice.active] or nil
    local elapsed = now - p.partAt
    local length = p.partSeconds[p.part] or 1
    if p.volume ~= opts.voiceVol then
      p.volume = opts.voiceVol
      method(player, 'setVolume', p.volume)
    end
    if not p.heardAt and method(player, 'playing') == true and method(player, 'hasAudio') == true then
      p.heardAt = now
      Voice.failures, Voice.suspect = 0, false
      -- From play() to sound, for the diagnostics page
      Voice.latencyMs = (clock() - p.playClock) * 1000
    end
    local done = p.heardAt and now - p.heardAt >= length + 0.12
    if not done and not p.heardAt and elapsed >= length + 1.5 then
      -- The player never said that it plays. It may still have: the navi goes on playing, and says in the settings
      -- that there seems to be no sound once that happened a few times in a row
      done = true
      Voice.failures = Voice.failures + 1
      Voice.loaded[Voice.active] = nil
      if Voice.failures >= 3 and not Voice.suspect then
        Voice.suspect = true
        logOnce('voice-silent', 'the voice clips do not seem to play (the media player never reports sound)')
      end
    end
    if done then
      if p.part < #p.urls then
        Voice.playPart(p, p.part + 1)
      else
        Voice.finish()
      end
    end
  elseif p and now - p.sayAt >= p.seconds then
    Voice.finish()
  end

  if not Voice.current then
    while #Voice.queue > 0 do
      local nextPrompt = Voice.queue[1]
      if nextPrompt.expires and now > nextPrompt.expires then
        table.remove(Voice.queue, 1)
        Voice.note(nextPrompt, 'stale')
      elseif now < Voice.lastEnd + (nextPrompt.gap or 0.3) then
        break
      else
        table.remove(Voice.queue, 1)
        -- The voice may have been switched off since the prompt was queued
        if nextPrompt.spoken and not Voice.canSpeak() then nextPrompt.spoken = nil end
        -- Its time is when the sentence starts: one that would be late after the chime goes without it
        if nextPrompt.chime and nextPrompt.expires and now + Chime.lead() > nextPrompt.expires then nextPrompt.noChime = true end
        Voice.start(nextPrompt)
        break
      end
    end
  end
end

-- The caption to show now and how strongly (it stays a moment after the prompt)
function Voice.captionNow()
  if Voice.current then return Voice.caption, easeOut((now - Voice.captionAt) / S.fade) end
  if Voice.caption and now < Voice.captionUntil then return Voice.caption, clamp((Voice.captionUntil - now) / 0.4, 0, 1) end
  return nil, 0
end

-- Radio ----------------------------------------------------------------------------------------------------------------
-- One media player on a stream address. Off until the player presses play; the last station is remembered, not
-- started. The voice lowers it to a quarter while it speaks (0.2 s down, 0.6 s up); streamer mode keeps it silent.

local Radio = {
  player = nil, url = nil, name = nil, state = 'stopped', startedAt = -100, gain = 1, applied = -1, meta = {}, metaAsked = {},
  test = nil, message = nil, messageAt = -100,
}

-- The stations: the server's (unless it has the radio off), then the player's own
function Radio.list()
  local list = {}
  if Info.features.radio ~= false then
    for _, s in ipairs(Info.radio) do list[#list + 1] = s end
  end
  for _, s in ipairs(Stations.list()) do list[#list + 1] = s end
  return list
end

function Radio.allowed() return Info.state ~= 'ready' or Info.features.radio ~= false end

function Radio.volume()
  if opts.streamer then return 0 end
  return opts.radioVol * Radio.gain
end

function Radio.ensurePlayer()
  if Radio.player ~= nil then return Radio.player or nil end
  if not ui.MediaPlayer then
    Radio.player = false
    return nil
  end
  -- CSP's own radio creates its player like this; an older CSP takes no second argument
  local ok, created = pcall(ui.MediaPlayer, nil, { musicSource = true })
  if not ok or not created then ok, created = pcall(ui.MediaPlayer) end
  if not ok or not created then
    Radio.player = false
    logOnce('radio', 'no media player: ' .. tostring(created))
    return nil
  end
  method(created, 'setAutoPlay', true)
  Radio.player = created
  return created
end

-- What the stream says about itself (icy headers), where the server sends them
function Radio.askMeta(url)
  if Radio.metaAsked[url] or type(web) ~= 'table' or web.request == nil then return end
  Radio.metaAsked[url] = true
  pcall(web.request, 'GET', url, { [':headers-only'] = true }, function(err, response)
    if err or type(response) ~= 'table' or type(response.headers) ~= 'table' then return end
    local h = response.headers
    if h['icy-name'] or h['icy-description'] then
      Radio.meta[url] = { name = h['icy-name'], description = h['icy-description'], genre = h['icy-genre'], bitrate = h['icy-br'] }
    end
  end)
end

-- HLS (.m3u8), which the media player can't play, through the server (/acg/navi/radio): by the station's relay id, or
-- by its address where the server relays the players' own too (RadioRelay: Any). The media player sends no headers,
-- so the player's key goes in the path. "#relay-aac", "#relay-mp3" or "#relay-none" after an address (the diagnostics
-- page) asks for that format or for the address itself; else the server's default. The address itself when the
-- server doesn't relay it
function Radio.isHls(url)
  local lower = tostring(url):lower()
  return lower:match('%.m3u8$') ~= nil or lower:match('%.m3u8[?#]') ~= nil
end

function Radio.source(station)
  local url, via = station.url, nil
  local plain, asked = url:match('^(.-)#relay%-(%a+)$')
  if plain then url, via = plain, asked end
  local relay = Info.data and Info.data.radioRelay
  if via == 'none' or type(relay) ~= 'table' or relay.mode == 'off' or not Net.base or not Net.hasKey then return url end
  local path
  if station.relay ~= nil then
    path = string.format('%d', tonumber(station.relay) or -1)
  elseif relay.mode == 'any' and (via or Radio.isHls(url)) then
    path = 'url'
  else
    return url
  end
  local format = (via == 'aac' or via == 'mp3') and via or (relay.format == 'mp3' and 'mp3' or 'aac')
  local address = Net.base .. '/acg/navi/radio/' .. tostring(Net.headers['X-Car-Id']) .. '/' .. tostring(Net.headers['X-Api-Key']) .. '/' .. path .. '.' .. format
  if path == 'url' then address = address .. '?u=' .. (url:gsub('[^%w%-%._~]', function(c) return string.format('%%%02X', c:byte()) end)) end
  return address
end

function Radio.play(station)
  local player = Radio.ensurePlayer()
  if not player then
    Radio.state = 'failed'
    return false
  end
  Radio.url, Radio.name, Radio.relay = station.url, station.name, station.relay
  Radio.state, Radio.startedAt = 'connecting', now
  Radio.applied = Radio.volume()
  method(player, 'setSource', Radio.source(station))
  method(player, 'setMuted', opts.streamer)
  method(player, 'setVolume', Radio.applied)
  method(player, 'play')
  if not Radio.test then setOption('station', station.url) end
  Radio.askMeta(station.url)
  return true
end

function Radio.stop()
  if Radio.player then
    method(Radio.player, 'pause')
    method(Radio.player, 'setSource', nil)
  end
  Radio.state, Radio.url, Radio.name, Radio.relay = 'stopped', nil, nil, nil
end

-- Diagnostics: plays an address for a few seconds and notes whether and how soon it sounds
function Radio.startTest(station, results)
  if Radio.test then return end
  local before = Radio.state ~= 'stopped' and { url = Radio.url, name = Radio.name, relay = Radio.relay } or nil
  Radio.test = { url = station.url, at = now, before = before, results = results }
  results[station.url] = { state = 'testing' }
  if not Radio.play(station) then
    results[station.url] = { state = 'no player' }
    Radio.test = nil
  end
end

function Radio.tick(dt)
  local target = Voice.speaking and 0.25 or 1
  if Radio.gain > target then
    Radio.gain = math.max(target, Radio.gain - dt * 0.75 / 0.2)
  elseif Radio.gain < target then
    Radio.gain = math.min(target, Radio.gain + dt * 0.75 / 0.6)
  end
  local player = Radio.player
  if not player or Radio.state == 'stopped' then return end
  local volume = Radio.volume()
  if math.abs(volume - Radio.applied) > 0.004 or (volume == 0) ~= (Radio.applied == 0) then
    method(player, 'setVolume', volume)
    method(player, 'setMuted', opts.streamer)
    Radio.applied = volume
  end
  -- Sound when the player both plays and has audio, as CSP's own radio reads it. Without that sign the stream is
  -- left running all the same (the sign may be missing, not the sound) and the panel says that nothing is heard yet
  if Radio.state == 'connecting' or Radio.state == 'silent' then
    if method(player, 'playing') == true and method(player, 'hasAudio') == true then
      Radio.state = 'playing'
      Radio.heardAfter = now - Radio.startedAt
    elseif Radio.state == 'connecting' and now - Radio.startedAt > 12 then
      Radio.state = 'silent'
    end
  end
  local test = Radio.test
  if test then
    local result = test.results[test.url]
    if Radio.state == 'playing' and result.state == 'testing' then
      result.state, result.seconds, test.heardAt = 'plays', Radio.heardAfter, now
    end
    if (test.heardAt and now - test.heardAt > 4) or Radio.state == 'failed' or now - test.at > 16 then
      if result.state == 'testing' then result.state = 'no sound reported' end
      Radio.test = nil
      Radio.stop()
      if test.before then Radio.play(test.before) end
    end
  end
end

-- Teleport -------------------------------------------------------------------------------------------------------------
-- The script only asks (ACG_NaviTeleport); the server decides and answers with the place and the way to face
-- (ACG_NaviTeleportResult), and the script then moves the car. A refusal is shown with its reason.

local Tele = { pending = nil, message = nil, messageAt = -100, messageOk = false, lastAt = -100, ghosts = {}, check = nil, last = nil, events = {} }

function Tele.canMove()
  return type(physics) == 'table' and physics.setCarPosition ~= nil
end

-- Offered when the server has it on and this CSP can move a car from an online script
function Tele.available()
  if Info.state ~= 'ready' or not Info.features.teleport or not Tele.canMove() or not Tele.events.request then return false end
  local need = tonumber(Info.csp.teleport) or 2651
  local code = patchCode()
  return code == 0 or code >= need
end

function Tele.freeAllowed() return Tele.available() and Info.teleport.mode == 'free' end

-- The way a car faces for a heading of [TELEPORT_DESTINATIONS], as FastTravelPlugin turns those headings into the
-- direction it hands to physics.setCarPosition (which is the opposite of the way the car then faces)
function Tele.lookOfHeading(heading)
  local offset = tonumber(try(ac.getCompassAngle, vec3(0, 0, -1))) or 0
  local a = math.rad(heading + offset)
  return -math.sin(a), -math.cos(a)
end

function Tele.say(text, ok)
  Tele.message, Tele.messageAt, Tele.messageOk = text, now, ok == true
end

-- landmark: its id of the server's list, nil for a point of the map (x, y, z; hasHeight: y is a road's height)
function Tele.ask(landmark, x, y, z, hasHeight)
  if Tele.pending or not Tele.available() or not Tele.events.request then return false end
  Tele.pending = { at = now, landmark = landmark }
  Tele.say(tr().asking, true)
  pcall(Tele.events.request, {
    position = vec3(x or 0, y or 0, z or 0), landmark = landmark or 65535, slot = 255, flags = (not landmark and hasHeight) and 1 or 0,
  })
  return true
end

function Tele.onResult(msg)
  local result = tonumber(msg.result) or 1
  local wait = tonumber(msg.wait) or 0
  Tele.pending = nil
  if result ~= 0 then
    local reason = tr().refused[result] or tr().refused[1]
    Tele.say(type(reason) == 'function' and reason(wait) or reason, false)
    return
  end
  if not Tele.canMove() then return end
  local flags = tonumber(msg.flags) or 0
  local lx, lz
  if flags % 2 == 1 then
    lx, lz = Tele.lookOfHeading(tonumber(msg.heading) or 0)
  else
    lx, lz = msg.direction.x, msg.direction.z
    local length = math.sqrt(lx * lx + lz * lz)
    if length < 1e-3 then lx, lz, length = 0, -1, 1 end
    lx, lz = lx / length, lz / length
  end
  local sign = cfg.directionSign
  local ok, err = pcall(physics.setCarPosition, 0, vec3(msg.position.x, msg.position.y, msg.position.z), vec3(lx * sign, 0, lz * sign))
  if not ok then
    logOnce('teleport', err)
    return
  end
  if physics.setCarVelocity ~= nil then pcall(physics.setCarVelocity, 0, vec3(0, 0, 0)) end
  Tele.lastAt = now
  Tele.last = { x = msg.position.x, z = msg.position.z, lookX = lx, lookZ = lz }
  -- A moment later: does the car face the way it should (the direction sign of the diagnostics page)
  Tele.check = { at = now + 1.0, lookX = lx, lookZ = lz }
  Tele.say(tr().moved, true)
  Map.recentre()
end

-- The server says a car just teleported: for a few seconds nothing collides with it, where CSP can do that
function Tele.onGhost(sessionId, seconds)
  if type(physics) ~= 'table' or physics.disableCarCollisions == nil then return end
  local need = tonumber(Info.csp and Info.csp.ghost) or 3424
  local code = patchCode()
  if code ~= 0 and code < need then return end
  local sim = ac.getSim and ac.getSim()
  for i = 0, (sim and sim.carsCount or 0) - 1 do
    local car = ac.getCar(i)
    if car and car.sessionID == sessionId then
      if pcall(physics.disableCarCollisions, i, true) then Tele.ghosts[i] = now + clamp(seconds, 1, 30) end
      return
    end
  end
end

function Tele.tick()
  if Tele.pending and now - Tele.pending.at > 5 then
    Tele.pending = nil
    Tele.say(tr().refused.timeout, false)
  end
  for index, untilTime in pairs(Tele.ghosts) do
    if now >= untilTime then
      pcall(physics.disableCarCollisions, index, false)
      Tele.ghosts[index] = nil
    end
  end
  local check = Tele.check
  if check and now >= check.at then
    Tele.check = nil
    local car = ac.getCar and ac.getCar(0)
    if car and car.look then
      local dot = car.look.x * check.lookX + car.look.z * check.lookZ
      Tele.last.dot = dot
      Tele.last.facing = dot > 0.5 and 'ok' or dot < -0.5 and 'reversed' or 'sideways'
    end
  end
end

-- Route (/acg/navi/route) ----------------------------------------------------------------------------------------------
-- The server knows where the player's car is; the script says where to (a pin or a landmark) and which way the car
-- faces. One request at a time, a re-route at most every 5 s, and a "slow down" of the server (429) is obeyed.

local Route = {
  dest = nil, data = nil, state = 'none', want = nil, wantAt = -100, inFlight = false, lastRequest = -100, notBefore = -100,
  seq = 0, error = nil, rerouteFailures = 0, sent = 0, lastUrl = nil,
}
local Guide = {
  active = false, route = nil, s = 0, off = 0, offPrev = 0, offPrevAt = -100, offSince = nil, index = 1, lastTick = -100,
  rerouting = false, reroutes = {}, quiet = false, followed = 0, arrivedAt = -100, straightDue = false, searchSaid = false,
}

-- A number for an address: a point as the decimal mark whatever the system's language
local function num(value, digits)
  return (string.format('%.' .. digits .. 'f', value):gsub(',', '.'))
end

-- dest: { kind = 'lm', id } or { kind = 'pin', x, z }
function Route.url(dest, lookX, lookZ)
  local query = '/acg/navi/route?format=lua'
  if dest.kind == 'lm' then
    query = query .. '&lm=' .. string.format('%d', dest.id)
  else
    query = query .. '&to=' .. num(dest.x, 1) .. ',' .. num(dest.z, 1)
  end
  if lookX and (lookX ~= 0 or lookZ ~= 0) then query = query .. '&dir=' .. num(lookX, 3) .. ',' .. num(lookZ, 3) end
  return query
end

-- The answer as the guidance uses it: the line with the distance along it at every vertex (in 3D, as the server
-- measures "at" and "length"), the manoeuvres, what to say at the start
function Route.decode(data)
  if type(data) ~= 'table' or data.ok ~= true or type(data.line) ~= 'table' then return nil end
  local xs, ys, zs, n = Graph.decodeLine(data.line, tonumber(data.scale) or 0.1)
  if n < 2 then return nil end
  local ds = { 0 }
  for i = 2, n do
    local dx, dy, dz = xs[i] - xs[i - 1], ys[i] - ys[i - 1], zs[i] - zs[i - 1]
    ds[i] = ds[i - 1] + math.sqrt(dx * dx + dy * dy + dz * dz)
  end
  local r = { x = xs, y = ys, z = zs, d = ds, n = n, length = ds[n], seconds = tonumber(data.time) or 0, man = {}, edges = {}, landmark = data.landmark }
  local say = type(data.say) == 'table' and data.say or {}
  r.say = { start = say.start or {}, remaining = say.remaining or {}, eta = say.eta or {} }
  -- Ids of the server are 0-based: the edges of the graph here are counted from 1
  for _, e in ipairs(type(data.edges) == 'table' and data.edges or {}) do r.edges[(tonumber(e) or -1) + 1] = true end
  for _, m in ipairs(type(data.manoeuvres) == 'table' and data.manoeuvres or {}) do
    if type(m) == 'table' then
      r.man[#r.man + 1] = {
        kind = tostring(m.kind or ''), side = tostring(m.side or ''), at = clamp(tonumber(m.at) or 0, 0, r.length), announce = m.announce ~= false,
        tpl = m.tpl or 'call', clips = m.clips or {}, short = m.short or {}, fallback = m.fallback or {}, name = m.name, toward = m.toward,
        route = m.route, surface = m.surface == true, angle = tonumber(m.angle) or 0, stage = 0,
      }
    end
  end
  local to = type(data.to) == 'table' and data.to or {}
  local pos = type(to.pos) == 'table' and to.pos or {}
  r.toX, r.toZ = tonumber(pos[1]) or xs[n], tonumber(pos[3]) or zs[n]
  r.toOff = tonumber(to.distance) or 0
  return r
end

function Route.set(dest)
  if Guide.active then Guide.stop(false) end
  -- What was being said was about the destination before
  Voice.clear()
  Route.dest, Route.data, Route.state, Route.error = dest, nil, 'pending', nil
  Route.want, Route.wantAt = 'set', now
end

function Route.setPin(x, z) Route.set({ kind = 'pin', x = x, z = z }) end

function Route.setLandmark(l)
  Route.set({ kind = 'lm', id = l.id, x = l.x, z = l.z, landmark = l })
end

function Route.clear()
  if Guide.active then Guide.stop(false) end
  Route.dest, Route.data, Route.state, Route.want, Route.error = nil, nil, 'none', nil, nil
end

function Route.destName()
  local d = Route.dest
  if not d then return '' end
  if d.kind == 'lm' then return nameOf(d.landmark) or tr().destination end
  return tr().pin
end

function Route.failed(reason, status)
  if reason == 'reroute' then
    -- The old route stays; said once, tried again later
    Route.rerouteFailures = Route.rerouteFailures + 1
    if not Guide.searchSaid and Guide.active and not Guide.quiet then
      Guide.searchSaid = true
      Voice.say({ clips = { 'rr.search' }, tag = 'search' })
    end
    if Route.rerouteFailures < 4 then Route.want, Route.wantAt = 'reroute', now else Guide.rerouting = false end
  else
    Route.state, Route.error = 'failed', status
  end
end

function Route.send()
  local reason, dest = Route.want, Route.dest
  Route.want = nil
  Route.inFlight, Route.lastRequest = true, now
  Route.seq = Route.seq + 1
  Route.sent = Route.sent + 1
  Route.lastUrl = Route.url(dest, Map.lookX, Map.lookZ)
  Net.get(Route.lastUrl, true, function(body, status, headers)
    Route.inFlight = false
    -- Another destination was chosen meanwhile: its own request follows
    if dest ~= Route.dest then return end
    if not body then
      if status == 429 then
        Route.notBefore = now + clamp(tonumber(headers['retry-after'] or headers['Retry-After']) or 2, 1, 60)
        Route.want = reason
        return
      end
      Route.failed(reason, status)
      return
    end
    local data = Net.parse(body)
    if not data then
      Route.failed(reason, status)
    elseif data.ok ~= true then
      if reason == 'reroute' then
        Route.failed(reason, status)
      else
        Route.state, Route.error, Route.data = 'noroute', tostring(data.error or ''), nil
        Voice.say({ clips = { 'sys.no_route' }, tag = 'noroute' })
      end
    else
      local route = Route.decode(data)
      if not route then
        Route.failed(reason, status)
        return
      end
      Route.data, Route.state, Route.error, Route.rerouteFailures = route, 'ready', nil, 0
      if reason == 'reroute' then
        if Guide.active then Guide.begin(route, true) end
      else
        Voice.say({ clips = { 'sys.dest_set' }, tag = 'dest' })
      end
    end
  end)
end

function Route.update()
  if Route.inFlight and now - Route.lastRequest > 20 then
    -- No answer at all
    Route.inFlight = false
    Route.failed(Route.dest and Guide.rerouting and 'reroute' or 'set', 0)
  end
  if not Route.want or Route.inFlight or not Route.dest then return end
  if not Net.hasKey then
    -- The player's key has not come yet (it follows the hello)
    if now - Route.wantAt > 10 then
      Route.want = nil
      Route.state, Route.error = 'failed', 401
    end
    return
  end
  local gap = Route.want == 'reroute' and 5 or 1
  if now < Route.notBefore or now - Route.lastRequest < gap then return end
  Route.send()
end

-- Guidance -------------------------------------------------------------------------------------------------------------
-- Ten times a second: where the car is along the route's line, whether it left the route, whether it arrived, and
-- what is to be said. A manoeuvre is called up to three times, planned in time rather than distance (at 200 km/h,
-- 500 m is nine seconds): early (a minute before), middle (25 s) and last (8 s, "まもなく"), each naming the distance
-- at that moment in a round figure there is a clip for. A turn in the streets is called twice, nearer: 300 to 700 m
-- before ("およそ300メートル先、交差点を、左折です。") and 80 to 200 m ("まもなく、左折です。"). Each call starts
-- with the chime.

local EARLY = { { 5000, 'dist.5km' }, { 3000, 'dist.3km' }, { 2000, 'dist.2km' }, { 1000, 'dist.1km' } }
local MIDDLE = { { 1000, 'dist.1km' }, { 700, 'dist.700m' }, { 500, 'dist.500m' }, { 300, 'dist.300m' } }
local STREET = { { 700, 'dist.700m' }, { 500, 'dist.500m' }, { 300, 'dist.300m' }, { 200, 'dist.200m' }, { 100, 'dist.100m' } }

Guide.offMeters = 25
Guide.offHeight = 4
Guide.offSeconds = 2
Guide.minSpeed = 40 / 3.6

function Guide.lead(list, dist)
  local best = list[1]
  for _, item in ipairs(list) do
    if math.abs(item[1] - dist) < math.abs(best[1] - dist) then best = item end
  end
  return best[2]
end

-- When the calls of a manoeuvre are due, as distances before it at a speed. In the streets there is no early call
-- (nil): the next corner is never far
function Guide.triggers(v, street)
  if street then return nil, clamp(18 * v, 300, 700), clamp(6 * v, 80, 200) end
  return 60 * v, 25 * v, clamp(8 * v, 150, 600)
end

-- The nearest a middle call may be (its round figure would be too near the last call's)
function Guide.middleMin(street) return street and 150 or 300 end

local function append(list, more)
  for _, item in ipairs(more) do list[#list + 1] = item end
  return list
end

-- The next manoeuvre with a direction after index i that would be said in one breath with the one at i
function Guide.chained(i, v)
  local r = Guide.route
  local m = r.man[i]
  local within = m.surface and math.max(150, 8 * v) or math.max(400, 12 * v)
  for j = i + 1, #r.man do
    local other = r.man[j]
    if other.at - m.at >= within then return nil end
    if other.announce and other.tpl == 'call' and other.side ~= 'keep' and #other.short > 0 then return other end
  end
  return nil
end

-- The clips of a call: stage 1 early, 2 middle, 3 last. Returns the sentence, its fallback, and its text when two
-- manoeuvres are said together (each has its own names)
function Guide.callClips(i, stage, dist, v)
  local m = Guide.route.man[i]
  if stage == 3 then
    local clips = append({ 'dist.soon' }, m.short)
    local chained = Guide.chained(i, v)
    local text = nil
    if chained then
      local second = append({ 'dist.then' }, chained.short)
      text = clipsText(clips, m) .. (lang == 'en' and ' ' or '') .. clipsText(second, chained)
      append(clips, second)
    end
    return clips, append({ 'dist.soon' }, #m.fallback > 0 and m.fallback or m.short), text
  end
  local lead = Guide.lead(stage == 1 and EARLY or m.surface and STREET or MIDDLE, dist)
  return append({ lead }, m.clips), #m.fallback > 0 and append({ lead }, m.fallback) or nil
end

-- A caution is not said when a direction is due within 8 s of it, or when the player switched cautions off
function Guide.cautionAllowed(i, v)
  if not opts.cautions then return false end
  local r = Guide.route
  local at = r.man[i].at
  for j, other in ipairs(r.man) do
    if j ~= i and other.announce and other.tpl == 'call' and math.abs(other.at - at) < 8 * v then return false end
  end
  return true
end

-- Says a prompt of the guidance (nothing while the voice stays quiet after too many re-routes)
function Guide.say(prompt)
  if Guide.quiet then return end
  return Voice.say(prompt)
end

-- Where the car is along the line: searched around the last place, over the whole line when asked or when the car
-- is nowhere near it (a reset, a teleport). Returns how far off the line (m) and off its height (m)
function Guide.locate(whole)
  local r = Guide.route
  local iFrom, iTo = 1, r.n
  if not whole then
    iFrom = Geo.indexAt(r.d, r.n, Guide.s - 150)
    iTo = math.min(r.n, Geo.indexAt(r.d, r.n, Guide.s + 150) + 1)
  end
  local s, off, i = Geo.project(r.x, r.z, r.d, Map.carX, Map.carZ, iFrom, iTo)
  if not whole and off > 60 then
    local s2, off2, i2 = Geo.project(r.x, r.z, r.d, Map.carX, Map.carZ, 1, r.n)
    if off2 < Guide.offMeters then s, off, i = s2, off2, i2 end
  end
  local span = r.d[i + 1] - r.d[i]
  local t = span > 1e-6 and (s - r.d[i]) / span or 0
  local height = math.abs(r.y[i] + (r.y[i + 1] - r.y[i]) * t - Map.carY)
  Guide.s, Guide.off = s, off
  return off, height
end

function Guide.begin(route, rerouted)
  Guide.active, Guide.route = true, route
  Guide.s, Guide.index, Guide.offSince, Guide.rerouting, Guide.searchSaid = 0, 1, nil, false, false
  Guide.offPrev, Guide.offPrevAt, Guide.followed = 0, now, 0
  for _, m in ipairs(route.man) do m.stage, m.saidSoon, m.called, m.prepared, m.passed = 0, false, false, nil, false end
  if Map.hasCar then Guide.locate(true) end
  if rerouted then
    Guide.say({ clips = { 'rr.new' }, tag = 'reroute' })
  else
    Guide.quiet, Guide.reroutes = false, {}
    local context = { landmark = route.landmark }
    Guide.say({ clips = route.say.start, fallback = { 'sys.start', 'sys.caution' }, context = context, tag = 'start' })
    if #route.say.remaining > 0 then
      Guide.say({ clips = append(append({}, route.say.remaining), route.say.eta), fallback = route.say.remaining, tag = 'remaining' })
    end
  end
  Guide.straightDue = true
end

function Guide.start()
  if Route.state ~= 'ready' or not Route.data then return false end
  Guide.begin(Route.data, false)
  return true
end

function Guide.stop(announce)
  if not Guide.active then return end
  Guide.active, Guide.route, Guide.rerouting = false, nil, false
  Voice.clear()
  if announce then Voice.say({ clips = { 'sys.cancel' }, tag = 'cancel' }) end
end

function Guide.remaining()
  local r = Guide.route
  if not r then return 0, 0 end
  local metres = math.max(0, r.length - Guide.s)
  return metres, r.length > 0 and r.seconds * metres / r.length or 0
end

-- The manoeuvre the panel shows: the next one with a direction, or the arrival
function Guide.nextManoeuvre()
  local r = Guide.route
  if not r then return nil end
  for i = Guide.index, #r.man do
    local m = r.man[i]
    if m.announce and (m.tpl == 'call' or m.tpl == 'arrive') and m.at >= Guide.s - 5 then return m, m.at - Guide.s end
  end
  return nil
end

function Guide.leftRoute()
  if Guide.rerouting then return end
  Guide.rerouting, Guide.offSince, Guide.followed = true, nil, 0
  -- Someone just cruising: after three re-routes within a minute the voice stays quiet until a route is followed again
  local recent = {}
  for _, t in ipairs(Guide.reroutes) do
    if now - t < 60 then recent[#recent + 1] = t end
  end
  recent[#recent + 1] = now
  Guide.reroutes = recent
  if #recent > 3 then Guide.quiet = true end
  Guide.say({ clips = { 'rr.off' }, urgent = true, tag = 'off' })
  Route.rerouteFailures = 0
  Route.want, Route.wantAt = 'reroute', now
end

function Guide.arrive()
  local r = Guide.route
  local last = r.man[#r.man]
  Guide.active, Guide.route, Guide.rerouting = false, nil, false
  Guide.arrivedAt = now
  local clips = last and last.tpl == 'arrive' and #last.short > 0 and last.short or { 'ar.done' }
  if not Guide.quiet then Voice.say({ clips = clips, fallback = { 'ar.done' }, urgent = true, chime = true, tag = 'arrived' }) end
  Guide.quiet = false
  Route.dest, Route.data, Route.state, Route.want = nil, nil, 'none', nil
end

-- What is due for the manoeuvre at index i, dist metres ahead (negative: behind), at speed v
function Guide.consider(i, dist, v)
  local m = Guide.route.man[i]
  if not m.announce then return end
  if m.tpl == 'arrive' then
    -- "まもなく、目的地付近です。": 300 m or 12 s before the end
    if not m.saidSoon and dist <= math.max(300, 12 * v) and dist > 60 then
      m.saidSoon = true
      Guide.say({ clips = m.clips, fallback = m.fallback, tag = 'arrive-soon', chime = true, expires = now + math.max(0, (dist - 60) / v) })
    end
    return
  end
  if m.tpl ~= 'call' then
    if m.kind == 'route' then
      -- The name of the road just entered
      if m.stage == 0 and dist <= -5 and dist > -400 then
        m.stage = 3
        if #m.clips > 0 then Guide.say({ clips = m.clips, context = m, tag = 'route', expires = now + 8 }) end
      end
      return
    end
    -- A caution or another whole sentence: once, 300 to 500 m before; its short form (if it has one) as a last call
    local trigger = clamp(15 * v, 300, 500)
    if m.stage == 0 and dist <= trigger then
      m.stage = 2
      if dist >= 80 and #m.clips > 0 and (m.kind == 'join' or m.kind == 'toll' or Guide.cautionAllowed(i, v)) then
        Guide.say({ clips = m.clips, fallback = #m.fallback > 0 and m.fallback or nil, context = m, tag = m.kind, chime = true, expires = now + math.max(1, (dist - 60) / v) })
      end
    end
    local _, _, last = Guide.triggers(v)
    if m.stage == 2 and #m.short > 0 and dist <= last and dist > 20 then
      m.stage = 3
      Guide.say({ clips = m.short, context = m, tag = m.kind .. '-soon', chime = true, expires = now + dist / v })
    end
    return
  end

  if dist <= 0 then return end
  local early, middle, last = Guide.triggers(v, m.surface)
  local nearest = Guide.middleMin(m.surface)
  local stage = dist <= last and 3 or dist <= middle and 2 or early and dist <= early and 1 or 0
  -- A few seconds before a call is due its sentence is asked for
  local nextStage = m.stage < 1 and early and dist > early and 1 or m.stage < 2 and dist > middle and 2 or m.stage < 3 and dist > last and 3 or nil
  if nextStage and nextStage > stage and m.prepared ~= nextStage then
    local at = nextStage == 1 and early or nextStage == 2 and middle or last
    if dist - at < 4 * v and (nextStage == 3 or at >= (nextStage == 1 and 1000 or nearest)) and not (m.side == 'keep' and m.stage > 0) then
      m.prepared = nextStage
      local clips, fallback = Guide.callClips(i, nextStage, at, v)
      Voice.prepare(clips, fallback)
    end
  end
  if stage == 0 or stage <= m.stage then return end
  m.stage = stage
  -- Staying on the road at a fork is said once
  if m.side == 'keep' and m.called then return end
  -- Too near for the round figures of this call: the next one says it
  if stage == 1 and dist < 1000 then return end
  if stage == 2 and dist < nearest then return end
  local clips, fallback, text = Guide.callClips(i, stage, dist, v)
  m.called = true
  if stage == 3 then
    -- The last call is never dropped: it stops whatever is being said
    Guide.say({ clips = clips, fallback = fallback, context = m, text = text, urgent = true, chime = true, tag = 'last' })
  else
    -- Dropped if it could not end 3 s before the manoeuvre; not right on top of the sentence before it
    local seconds = Voice.canSpeak() and Voice.seconds(Voice.resolve(clips, fallback) or {}) or 3
    Guide.say({ clips = clips, fallback = fallback, context = m, gap = 1.5, chime = true, tag = stage == 1 and 'early' or 'middle', expires = now + dist / v - 3 - seconds })
  end
end

function Guide.tick()
  local r = Guide.route
  if not Guide.active or not r or not Map.hasCar then return end
  local before = Guide.s
  local off, height = Guide.locate(false)
  local v = math.max(Map.carSpeed, Guide.minSpeed)

  -- Off the route: 25 m (or 4 m of height) away for 2 s, or on another road of the map and getting farther away
  local leaving = off > Guide.offMeters or height > Guide.offHeight
  if not leaving and off > 8 and off > Guide.offPrev + 1 then
    leaving = Graph.nearestEdge(Map.carX, Map.carY, Map.carZ, 8, Guide.offHeight, r.edges) ~= nil
  end
  if now - Guide.offPrevAt >= 1 then Guide.offPrev, Guide.offPrevAt = off, now end
  if leaving and now - Tele.lastAt > 5 then
    Guide.offSince = Guide.offSince or now
    if now - Guide.offSince >= Guide.offSeconds then Guide.leftRoute() end
  else
    Guide.offSince = nil
    if not leaving then
      -- Following the route again: after 500 m the voice speaks again
      Guide.followed = Guide.followed + math.max(0, Guide.s - before)
      if Guide.quiet and Guide.followed >= 500 then Guide.quiet, Guide.reroutes = false, {} end
    end
  end
  if Guide.rerouting then return end

  -- Arrival: 40 m before the end of the line, or its end; a destination off the road (a place of a parking area)
  -- within 60 m. Only on the road of the route: a car beside its last metres or on another level (the last turn
  -- missed, in the two seconds before that counts as off the route) has not arrived
  local left = r.length - Guide.s
  local dx, dz = Map.carX - r.toX, Map.carZ - r.toZ
  local onLine = off <= Guide.offMeters and height <= Guide.offHeight
  local atPlace = r.toOff > 15 and dx * dx + dz * dz <= 60 * 60 and left < 300 and math.abs(Map.carY - r.y[r.n]) <= Guide.offHeight
  if (left <= 40 and onLine) or atPlace then
    Guide.arrive()
    return
  end

  -- One direction at a time: the calls of the one after it start once this one is behind (said together with it
  -- when they are close: Guide.chained)
  while Guide.index <= #r.man and r.man[Guide.index].at < Guide.s - 400 do Guide.index = Guide.index + 1 end
  local direction = false
  for i = Guide.index, #r.man do
    local m = r.man[i]
    local dist = m.at - Guide.s
    if dist > 60 * v + 4 * v + 600 then break end
    local isDirection = m.tpl == 'call' and m.announce
    if not (isDirection and direction) then Guide.consider(i, dist, v) end
    if isDirection and dist > -20 then direction = true end
    if not m.passed and dist <= -20 then
      m.passed = true
      if isDirection then Guide.straightDue = true end
    end
  end

  -- A long way to the next direction: "この先、しばらく道なりです。", once after the start and after each direction
  if Guide.straightDue then
    Guide.straightDue = false
    for i = Guide.index, #r.man do
      local m = r.man[i]
      if m.announce and (m.tpl == 'call' or m.tpl == 'arrive') and m.at > Guide.s then
        if m.at - Guide.s > 3000 then Guide.say({ clips = { 'st.long' }, tag = 'straight', gap = 1, expires = now + 20 }) end
        break
      end
    end
  end
end

-- Window ---------------------------------------------------------------------------------------------------------------
-- Drawn straight into the screen like the HUD, with the mouse read by hand: a title strip to move it by, a grip in
-- the corner to size it (always 16:9), the map under the strip and the lists over the map.

local Win = {
  open = opts.open, opened = opts.open, x = 0, y = 0, w = 0, h = 0, scr = 1, panel = nil, drag = nil, hover = false,
  mouse = { x = -1, y = -1, down = false, clicked = false, released = false, wheel = 0, wasDown = false },
  scroll = {}, filter = 'all', query = '', clipTop = nil, clipBottom = nil, clicks = 0, wheels = 0, captureBroken = false,
  press = nil, toast = nil, toastAt = -100, toastOk = true, screenW = 1920, screenH = 1080, clipDepth = 0,
}

function Win.setOpen(value)
  Win.open = value == true
  if Win.open then Win.opened = true end
  setOption('open', Win.open)
end

function Win.say(text, ok)
  Win.toast, Win.toastAt, Win.toastOk = text, now, ok ~= false
end

-- Distances as shown: the figure and its unit, in the player's units
local function fmtDist(metres)
  if opts.units == 'mi' then
    local miles = metres / 1609.344
    if miles < 0.1 then return string.format('%d', math.floor(metres * 3.28084 / 50 + 0.5) * 50), 'ft' end
    return string.format(miles < 100 and '%.1f' or '%.0f', miles), 'mi'
  end
  if metres < 1000 then return string.format('%d', math.floor(metres / 10 + 0.5) * 10), 'm' end
  return string.format(metres < 100000 and '%.1f' or '%.0f', metres / 1000), 'km'
end

local function fmtMinutes(seconds)
  local minutes = math.max(1, math.floor(seconds / 60 + 0.5))
  if lang == 'en' then return string.format('%d min', minutes) end
  return string.format('約 %d 分', minutes)
end

-- Reads the mouse for this frame. Clicks are told from the button going down when CSP has no ui.mouseClicked
function Win.readMouse()
  local m = Win.mouse
  local pos = try(ui.mousePos)
  m.x, m.y = pos and pos.x or -1, pos and pos.y or -1
  local down = try(ui.mouseDown) == true
  m.clicked = down and not m.wasDown
  m.released = m.wasDown and not down
  m.down, m.wasDown = down, down
  m.wheel = tonumber(try(ui.mouseWheel)) or 0
  if m.wheel ~= 0 then Win.wheels = Win.wheels + 1 end
end

function Win.inside(x1, y1, x2, y2)
  local m = Win.mouse
  return m.x >= x1 and m.x < x2 and m.y >= y1 and m.y < y2
end

-- Is the pointer on this rectangle, and was it clicked (a click goes to the first thing that asks for it). Inside a
-- scrolled list only what is within the list counts
function Win.hit(x1, y1, x2, y2)
  if Win.drag or not Win.inside(x1, y1, x2, y2) then return false, false end
  local m = Win.mouse
  if Win.clipTop and (m.y < Win.clipTop or m.y >= Win.clipBottom) then return false, false end
  if m.clicked then
    m.clicked = false
    return true, true
  end
  return true, false
end

function Win.pushClip(x1, y1, x2, y2)
  D.pushClip(x1, y1, x2, y2)
  Win.clipDepth = Win.clipDepth + 1
end

function Win.popClip()
  if Win.clipDepth > 0 then
    D.popClip()
    Win.clipDepth = Win.clipDepth - 1
  end
end

-- A button with a label: style 'light' (the thing to do), 'blue' (start), 'red', or dark. Returns clicked
function Win.pill(label, x1, y1, x2, y2, style, size)
  local over, clicked = Win.hit(x1, y1, x2, y2)
  local fill = style == 'light' and S.cellLight or style == 'blue' and S.blue or style == 'red' and S.red or rgbm(1, 1, 1, over and 0.20 or 0.11)
  if over and (style == 'light' or style == 'blue' or style == 'red') then fill = fade(fill, 0.86) end
  D.rect(x1, y1, x2, y2, fill, math.min(D.px(S.radius), (y2 - y1) / 2))
  local color = style == 'light' and S.onLight or S.text
  local font = D.fFor(label, 'SemiBold')
  size = D.fit(label, size or 13.5, font, (x2 - x1 - D.px(8)))
  D.text(label, size, (x1 + x2) / 2, (y1 + y2) / 2 + D.px(size) * 0.36, color, font, 0)
  return clicked
end

function Win.pillWidth(label, size)
  return D.measure(label, size or 13.5, D.fFor(label, 'SemiBold')) + D.px(20)
end

-- An on/off switch, x2 its right end. Returns clicked
function Win.switch(x2, cy, on)
  local w, h = D.px(40), D.px(22)
  local x1, y1 = x2 - w, cy - h / 2
  local _, clicked = Win.hit(x1 - D.px(4), y1 - D.px(4), x2 + D.px(4), y1 + h + D.px(4))
  D.rect(x1, y1, x2, y1 + h, on and S.blue or rgbm(1, 1, 1, 0.18), h / 2)
  local knob = on and x2 - h / 2 or x1 + h / 2
  D.circle(knob, cy, h / 2 - D.px(3), on and S.text or S.label)
  return clicked
end

-- A bar to set a value from 0 to 1 by clicking or dragging. Returns the new value while it is being set
function Win.slider(key, x1, cy, x2, value)
  local h = D.px(6)
  local id = 'slider:' .. key
  local over = not Win.drag and Win.inside(x1 - D.px(6), cy - D.px(11), x2 + D.px(6), cy + D.px(11))
    and not (Win.clipTop and (Win.mouse.y < Win.clipTop or Win.mouse.y >= Win.clipBottom))
  if over and Win.mouse.clicked then
    Win.mouse.clicked = false
    Win.drag = id
  end
  local result = nil
  if Win.drag == id then
    result = clamp((Win.mouse.x - x1) / math.max(1, x2 - x1), 0, 1)
    value = result
  end
  D.bar(x1, cy - h / 2, x2, cy + h / 2, value, S.blue)
  D.circle(x1 + (x2 - x1) * value, cy, D.px(7), S.text)
  return result
end

-- Icons of the title strip and the map, drawn with lines so that no image has to be loaded
local Icon = {}

function Icon.here(cx, cy, r, color)
  D.frame(cx - r, cy - r, cx + r, cy + r, color, r, math.max(1.5, D.px(1.6)))
  D.circle(cx, cy, r * 0.32, color)
  local t = math.max(1.5, D.px(1.6))
  D.line(cx, cy - r * 1.5, cx, cy - r, color, t)
  D.line(cx, cy + r, cx, cy + r * 1.5, color, t)
  D.line(cx - r * 1.5, cy, cx - r, cy, color, t)
  D.line(cx + r, cy, cx + r * 1.5, cy, color, t)
end

-- An arrow head pointing up, turned by an angle (clockwise)
function Icon.arrow(cx, cy, r, angle, color)
  local cos, sin = math.cos(angle), math.sin(angle)
  local function at(x, y) return cx + x * cos - y * sin, cy + x * sin + y * cos end
  local tx, ty = at(0, -r)
  local lx, ly = at(-r * 0.72, r * 0.82)
  local nx, ny = at(0, r * 0.38)
  local rx, ry = at(r * 0.72, r * 0.82)
  D.triangle(tx, ty, lx, ly, nx, ny, color)
  D.triangle(tx, ty, nx, ny, rx, ry, color)
end

function Icon.minus(cx, cy, r, color) D.line(cx - r, cy, cx + r, cy, color, math.max(1.5, D.px(2))) end
function Icon.plus(cx, cy, r, color)
  Icon.minus(cx, cy, r, color)
  D.line(cx, cy - r, cx, cy + r, color, math.max(1.5, D.px(2)))
end

function Icon.flag(cx, cy, r, color)
  local t = math.max(1.5, D.px(1.8))
  D.line(cx - r * 0.6, cy - r, cx - r * 0.6, cy + r, color, t)
  D.triangle(cx - r * 0.6, cy - r, cx + r * 0.9, cy - r * 0.45, cx - r * 0.6, cy + r * 0.1, color)
end

function Icon.radio(cx, cy, r, color)
  local t = math.max(1.5, D.px(1.6))
  D.frame(cx - r, cy - r * 0.35, cx + r, cy + r * 0.9, color, D.px(2), t)
  D.line(cx - r * 0.5, cy - r * 0.35, cx + r * 0.6, cy - r * 1.1, color, t)
  D.circle(cx + r * 0.45, cy + r * 0.28, r * 0.28, color)
  D.line(cx - r * 0.65, cy + r * 0.28, cx - r * 0.05, cy + r * 0.28, color, t)
end

function Icon.sliders(cx, cy, r, color)
  local t = math.max(1.5, D.px(1.6))
  for i = -1, 1 do
    local y = cy + i * r * 0.7
    D.line(cx - r, y, cx + r, y, color, t)
    D.circle(cx + (i == 0 and -r * 0.4 or r * 0.4), y, r * 0.27, color)
  end
end

function Icon.close(cx, cy, r, color)
  local t = math.max(1.5, D.px(1.8))
  D.line(cx - r, cy - r, cx + r, cy + r, color, t)
  D.line(cx - r, cy + r, cx + r, cy - r, color, t)
end

function Icon.back(cx, cy, r, color)
  D.polyline({ cx + r * 0.4, cy - r, cx - r * 0.5, cy, cx + r * 0.4, cy + r }, color, math.max(1.5, D.px(2)))
end

-- The map's direction: an arrow for heading up, an N for north up
function Icon.mode(cx, cy, r, color)
  if opts.mode == 'heading' then
    Icon.arrow(cx, cy, r * 1.15, 0, color)
  else
    D.text('N', 12.5, cx, cy + D.px(4.6), color, D.fNum('Bold'), 0)
  end
end

function Icon.play(cx, cy, r, color) D.triangle(cx - r * 0.6, cy - r, cx + r * 0.9, cy, cx - r * 0.6, cy + r, color) end
function Icon.stop(cx, cy, r, color) D.rect(cx - r * 0.75, cy - r * 0.75, cx + r * 0.75, cy + r * 0.75, color, D.px(1.5)) end

-- The sign of a manoeuvre for the guidance panel: which way the road goes
function Icon.manoeuvre(m, cx, cy, r, color)
  local t = math.max(2.5, r * 0.26)
  local kind, side = m.kind, m.side
  if kind == 'arrive' then
    -- A destination: a ring with a dot, in the colour of the pin
    D.circle(cx, cy - r * 0.15, r * 0.7, S.yellow)
    D.circle(cx, cy - r * 0.15, r * 0.3, S.onLight)
    D.triangle(cx - r * 0.42, cy + r * 0.38, cx + r * 0.42, cy + r * 0.38, cx, cy + r, S.yellow)
    return
  end
  if kind == 'join' or kind == 'merge-caution' then
    local from = side == 'left' and -1 or 1
    D.polyline({ cx, cy + r, cx, cy - r * 0.9 }, color, t)
    D.polyline({ cx + from * r * 0.8, cy + r, cx + from * r * 0.8, cy + r * 0.3, cx, cy - r * 0.3 }, fade(color, 0.6), t)
    return
  end
  if kind == 'turn' and (side == 'left' or side == 'right') then
    -- A turn in the streets: up to the crossing road (dim), then along it
    local turn = side == 'left' and -1 or 1
    D.polyline({ cx - r, cy - r * 0.2, cx + r, cy - r * 0.2 }, fade(color, 0.32), t)
    D.polyline({ cx - turn * r * 0.45, cy + r, cx - turn * r * 0.45, cy - r * 0.2, cx + turn * r * 0.2, cy - r * 0.2 }, color, t)
    Icon.arrow(cx + turn * r * 0.38, cy - r * 0.2, r * 0.6, turn * math.pi / 2, color)
    return
  end
  if kind == 'turn' and side == 'uturn' then
    -- Up, round to the right (the far side of the road in Japan) and back down
    local pts = { cx - r * 0.4, cy + r }
    for k = 0, 6 do
      local a = math.pi - k * math.pi / 6
      pts[#pts + 1], pts[#pts + 2] = cx + math.cos(a) * r * 0.4, cy - r * 0.3 - math.sin(a) * r * 0.4
    end
    pts[#pts + 1], pts[#pts + 2] = cx + r * 0.4, cy + r * 0.2
    D.polyline(pts, color, t)
    Icon.arrow(cx + r * 0.4, cy + r * 0.38, r * 0.6, math.pi, color)
    return
  end
  local dir = (side == 'left' or side == 'bear-left') and -1 or (side == 'right' or side == 'bear-right') and 1 or 0
  if dir == 0 then
    D.polyline({ cx, cy + r, cx, cy - r * 0.35 }, color, t)
    Icon.arrow(cx, cy - r * 0.45, r * 0.62, 0, color)
    return
  end
  -- The road going on (dim) and the way to take, leaving to its side
  D.polyline({ cx - dir * r * 0.35, cy + r, cx - dir * r * 0.35, cy - r * 0.9 }, fade(color, 0.32), t)
  D.polyline({ cx - dir * r * 0.35, cy + r, cx - dir * r * 0.35, cy + r * 0.15, cx + dir * r * 0.35, cy - r * 0.4 }, color, t)
  Icon.arrow(cx + dir * r * 0.48, cy - r * 0.5, r * 0.6, dir * math.rad(52), color)
end

-- A landmark on the map or in the list: a cell in the colour of its type with its letter
function Icon.landmark(kind, cx, cy, r)
  local color = kind == 'PA' and S.lmPa or kind == 'ST' and S.lmSt or S.lmSp
  D.rect(cx - r, cy - r, cx + r, cy + r, color, kind == 'SP' and r or D.px(3))
  if kind == 'PA' or kind == 'ST' then
    local letter = kind == 'PA' and 'P' or 'S'
    D.text(letter, r * 1.35 / D.sc, cx, cy + r * 0.5, kind == 'ST' and S.onLight or S.text, D.fNum('Bold'), 0)
  else
    D.circle(cx, cy, r * 0.4, S.text)
  end
end

-- The texts of the guidance panel for a manoeuvre: the way to go, and where (name, signs, or what it is)
function Win.manoeuvreTexts(m)
  local ja = lang ~= 'en'
  if m.kind == 'arrive' then
    local side = m.side == 'left' and (ja and '左側' or 'on the left') or m.side == 'right' and (ja and '右側' or 'on the right') or ''
    return ja and '目的地' or 'Destination', side
  end
  local turn = m.kind == 'turn'
  local way = turn and m.side == 'left' and (ja and '左折' or 'Turn left') or turn and m.side == 'right' and (ja and '右折' or 'Turn right')
    or m.side == 'left' and (ja and '左方向' or 'Keep left') or m.side == 'right' and (ja and '右方向' or 'Keep right')
    or m.side == 'bear-left' and (ja and '斜め左' or 'Bear left') or m.side == 'bear-right' and (ja and '斜め右' or 'Bear right')
    or m.side == 'straight' and (ja and '直進' or 'Straight on') or m.side == 'uturn' and (ja and 'Uターン' or 'U-turn')
    or m.side == 'center' and (ja and '中央' or 'Middle') or (ja and 'そのまま' or 'Stay on')
  local first = type(m.clips) == 'table' and m.clips[1] or ''
  -- A turn says where: at an intersection, or (between the junctions of a street) nothing
  local crossing = turn and (first == 'br.cross' or first:match('^cr%.') ~= nil)
  local what = m.kind == 'exit' and (ja and '出口' or 'Exit') or m.kind == 'pa' and (ja and 'パーキングエリア' or 'Parking area')
    or m.kind == 'enter' and (ja and '入口' or 'Entrance') or m.kind == 'join' and (ja and '合流' or 'Merge')
    or turn and (crossing and (ja and '交差点' or 'Intersection') or '') or (ja and '分岐' or 'Fork')
  local name = nameOf(m.name)
  if name then
    local space = ja and '' or ' '
    local suffix = m.kind == 'exit' and (ja and '出口' or ' exit') or m.kind == 'pa' and (name:find('PA') and '' or (space .. 'PA'))
      or (first:match('^jct%.') and (name:find('JCT') and '' or (space .. 'JCT')))
      or (first:match('^cr%.') and ((name:find('交差点') or name:lower():find('intersection')) and '' or (ja and '交差点' or ' intersection'))) or ''
    what = name .. suffix
  end
  if type(m.toward) == 'table' and #m.toward > 0 then
    local names = {}
    for i, n in ipairs(m.toward) do names[i] = nameOf(n) or '' end
    what = (name and (what .. '  ') or '') .. table.concat(names, ja and '・' or ' / ') .. (ja and ' 方面' or '')
  end
  return way, what
end

-- The next manoeuvre: sign, distance, way and place; to the right what is left of the route
function Win.drawGuidance(x1, y1, x2, y2, compact)
  local m, dist = Guide.nextManoeuvre()
  local h = y2 - y1
  D.rect(x1, y1, x2, y2, S.sign, compact and D.px(S.radius) or 0)
  local cell = h - D.px(14)
  local cx1, cy1 = x1 + D.px(8), y1 + D.px(7)
  D.rect(cx1, cy1, cx1 + cell, cy1 + cell, S.signCell, D.px(2))
  D.frame(cx1, cy1, cx1 + cell, cy1 + cell, S.signBorder, D.px(2))
  local left, time = Guide.remaining()
  local tx = cx1 + cell + D.px(12)
  -- What is left: on the right, two short lines
  local rx = x2 - D.px(10)
  local figure, unit = fmtDist(left)
  local leftText = (lang == 'en') and (figure .. ' ' .. unit .. ' ' .. tr().remaining) or (tr().remaining .. ' ' .. figure .. ' ' .. unit)
  local rw = math.max(D.measure(leftText, 13, D.fText('Medium')), D.measure(fmtMinutes(time), 13, D.fText('Medium')))
  D.text(leftText, 13, rx, y1 + h * 0.42, S.text, D.fText('Medium'), 1)
  D.text(fmtMinutes(time), 13, rx, y1 + h * 0.42 + D.px(19), S.signSoft, D.fText('Medium'), 1)
  local maxX = rx - rw - D.px(12)
  if not m then
    D.clip(tr().guiding, 17, tx, y1 + h * 0.5 + D.px(6), maxX, S.text, D.fText('SemiBold'))
    return
  end
  Icon.manoeuvre(m, cx1 + cell / 2, cy1 + cell / 2, cell * 0.34, S.text)
  local way, what = Win.manoeuvreTexts(m)
  local number, numberUnit = fmtDist(math.max(0, dist))
  local base = y1 + h * 0.5 + D.px(1)
  local nw = D.measure(number, S.sizeBig, D.fNum('SemiBold'))
  D.text(number, S.sizeBig, tx, base, S.text, D.fNum('SemiBold'))
  D.text(numberUnit, 14, tx + nw + D.px(4), base, S.signSoft, D.fNum('Medium'))
  local wx = tx + nw + D.px(4) + D.measure(numberUnit, 14, D.fNum('Medium')) + D.px(12)
  D.clip(way, 17, wx, base - D.px(1), maxX, S.text, D.fFor(way, 'SemiBold'))
  D.clip(what, 14, tx, base + D.px(21), maxX, S.text, D.fFor(what, 'Medium'))
end

-- A text in at most two lines of a width: broken after a comma, a full stop or a space, as late as the first line
-- allows. Returns the size to draw it in and the lines
function Win.twoLines(text, size, font, width)
  local fitted = D.fit(text, size, font, width)
  if D.measure(text, fitted, font) <= width then return fitted, text, nil end
  local best = nil
  local at = 1
  while true do
    local a, b = text:find('、', at, true)
    local c, d = text:find('。', at, true)
    local e, f = text:find(' ', at, true)
    local stop = math.min(b or math.huge, d or math.huge, f or math.huge)
    if stop == math.huge or stop >= #text then break end
    if D.measure(text:sub(1, stop), S.sizeMin, font) > width then break end
    best = stop
    at = stop + 1
  end
  if not best then return S.sizeMin, text, nil end
  return S.sizeMin, text:sub(1, best), (text:sub(best + 1):gsub('^ ', ''))
end

-- The words of the prompt being said (or shown instead): a line (two when it is long) under the guidance panel
function Win.drawCaption(x1, y, x2)
  local text, alpha = Voice.captionNow()
  if not text or alpha <= 0.01 or text == '' then return 0 end
  local width = x2 - x1 - D.px(20)
  local cache = Win.captionCache
  if not cache or cache.text ~= text or cache.width ~= width then
    local font = D.fFor(text, 'Medium')
    cache = { text = text, width = width, font = font }
    cache.size, cache.first, cache.second = Win.twoLines(text, 13.5, font, width)
    Win.captionCache = cache
  end
  local line = D.px(cache.size) * 1.38
  local h = cache.second and line * 2 + D.px(9) or D.px(26)
  D.rect(x1, y, x2, y + h, fade(S.signDeep, alpha))
  local base = cache.second and y + D.px(4) + line * 0.8 or y + h / 2 + D.px(cache.size) * 0.36
  D.clip(cache.first, cache.size, x1 + D.px(10), base, x2 - D.px(6), fade(S.text, alpha), cache.font)
  if cache.second then D.clip(cache.second, cache.size, x1 + D.px(10), base + line, x2 - D.px(6), fade(S.text, alpha), cache.font) end
  return h
end

-- A short message (a refused teleport, a station that could not be added) over the bottom of the map or a list
function Win.drawToast(x1, y2, x2)
  local text, at, ok = Win.toast, Win.toastAt, Win.toastOk
  if Tele.message and Tele.messageAt > at then text, at, ok = Tele.message, Tele.messageAt, Tele.messageOk end
  if not text or now - at > 4 then return end
  local alpha = math.min(easeOut((now - at) / S.fade), clamp((4 - (now - at)) / 0.4, 0, 1))
  local font = D.fFor(text, 'SemiBold')
  local size = D.fit(text, 13.5, font, x2 - x1 - D.px(52))
  local w = D.measure(text, size, font) + D.px(30)
  local h = D.px(28)
  local cx = (x1 + x2) / 2
  D.rect(cx - w / 2, y2 - h - D.px(8), cx + w / 2, y2 - D.px(8), fade(S.title, alpha), D.px(S.radius))
  D.frame(cx - w / 2, y2 - h - D.px(8), cx + w / 2, y2 - D.px(8), fade(S.hair, alpha), D.px(S.radius))
  D.rect(cx - w / 2, y2 - h - D.px(8), cx - w / 2 + D.px(4), y2 - D.px(8), fade(ok and S.blue or S.red, alpha), D.px(S.radius), CF.Left)
  D.text(text, size, cx + D.px(2), y2 - D.px(8) - h / 2 + D.px(size) * 0.36, fade(S.text, alpha), font, 0)
end

-- The destination and its route before guidance starts: name, distance and time, start and clear
function Win.drawRouteBar(x1, y1, x2, y2)
  local t = tr()
  D.rect(x1, y1, x2, y2, S.surfaceStrong)
  local cy = (y1 + y2) / 2
  local bx = x2 - D.px(8)
  local bh = D.px(26)
  -- Clear
  if select(2, Win.hit(bx - bh, cy - bh / 2, bx, cy + bh / 2)) then Route.clear() return end
  D.rect(bx - bh, cy - bh / 2, bx, cy + bh / 2, rgbm(1, 1, 1, 0.11), D.px(S.radius))
  Icon.close(bx - bh / 2, cy, bh * 0.2, S.soft)
  bx = bx - bh - D.px(6)
  if Route.state == 'ready' and Route.data then
    local w = Win.pillWidth(t.startGuide)
    if Win.pill(t.startGuide, bx - w, cy - bh / 2, bx, cy + bh / 2, 'blue') then Guide.start() end
    bx = bx - w - D.px(6)
    if Route.dest and Route.dest.kind == 'pin' and Tele.freeAllowed() and x2 - x1 > D.px(380) then
      w = Win.pillWidth(t.teleportHere)
      if Win.pill(t.teleportHere, bx - w, cy - bh / 2, bx, cy + bh / 2) then
        local r = Route.data
        Tele.ask(nil, r.x[r.n], r.y[r.n], r.z[r.n], true)
      end
      bx = bx - w - D.px(6)
    end
  end
  D.circle(x1 + D.px(14), cy, D.px(5), S.yellow)
  local name = Route.destName()
  local info
  if Route.state == 'ready' and Route.data then
    local figure, unit = fmtDist(Route.data.length)
    info = figure .. ' ' .. unit .. (lang == 'en' and ' · ' or '・') .. fmtMinutes(Route.data.seconds)
  elseif Route.state == 'pending' then
    info = t.searching
  elseif Route.state == 'noroute' then
    info = t.noRoute
  else
    info = t.routeFailed
  end
  local tx = x1 + D.px(26)
  D.clip(name, 14, tx, cy - D.px(2), bx - D.px(6), S.text, D.fFor(name, 'SemiBold'))
  D.clip(info, 12.5, tx, cy + D.px(14), bx - D.px(6), (Route.state == 'noroute' or Route.state == 'failed') and S.negText or S.label, D.fText('Medium'))
end

-- The map: roads, route, landmarks, pin, car; then what lies over it (scale, north, guidance, the route's bar)
function Win.drawMap(x1, y1, x2, y2)
  local t = tr()
  D.rect(x1, y1, x2, y2, S.mapBg, D.px(S.radius), CF.Bottom)
  -- The guidance panel and the route's bar lie over the map: the car stays in what is left free
  local freeTop = Guide.active and y1 + D.px(S.guideH) or y1
  local freeBottom = (Route.dest and not Guide.active) and y2 - D.px(S.barH) or y2
  if freeBottom - freeTop < (y2 - y1) * 0.3 then freeTop, freeBottom = y1, y2 end
  Map.place(x1, y1, x2, y2, freeTop, freeBottom)
  Win.pushClip(x1, y1, x2, y2)
  if Graph.count > 0 then Roads.drawView() end

  local r = Guide.active and Guide.route or Route.data
  if r then
    local wide, thin = clamp(D.px(7), 4, 12), clamp(D.px(4.2), 2.5, 8)
    if Guide.active then
      local px, py, pz, i = Geo.at(r.x, r.y, r.z, r.d, r.n, Guide.s)
      if i > 1 then Roads.polyline(r.x, r.z, 1, i, S.routeDone, thin) end
      Roads.polyline(r.x, r.z, i + 1, r.n, S.routeEdge, wide, px, pz)
      Roads.polyline(r.x, r.z, i + 1, r.n, S.route, thin, px, pz)
    else
      Roads.polyline(r.x, r.z, 1, r.n, S.routeEdge, wide)
      Roads.polyline(r.x, r.z, 1, r.n, S.route, thin)
    end
  end

  -- Landmarks: icons, with their names once the zoom is close enough for them not to pile up
  local names = Map.ppm > 0.06
  for _, l in ipairs(Info.landmarks) do
    local px, py = Map.toScreen(l.x, l.z)
    if px > x1 - 20 and px < x2 + 20 and py > y1 - 20 and py < y2 + 20 then
      local rr = D.px(l.type == 'SP' and 5 or 7.5)
      Icon.landmark(l.type, px, py, rr)
      if names then
        local label = nameOf(l) or l.group
        local font = D.fFor(label, 'Medium')
        D.text(label, 12, px + rr + D.px(4) + 1, py + D.px(4.5) + 1, S.roadEdge, font)
        D.text(label, 12, px + rr + D.px(4), py + D.px(4.5), S.soft, font)
      end
    end
  end

  -- Other players: never on an official server (the server says so), elsewhere the owner's choice
  if Info.features.players == true then
    local sim = ac.getSim and ac.getSim()
    for i = 1, (sim and sim.carsCount or 0) - 1 do
      local car = ac.getCar(i)
      if car and car.position and car.isConnected ~= false and car.isActive ~= false then
        local px, py = Map.toScreen(car.position.x, car.position.z)
        if px > x1 and px < x2 and py > y1 and py < y2 then
          D.circle(px, py, D.px(4.5), S.carEdge)
          D.circle(px, py, D.px(3.2), S.player)
        end
      end
    end
  end

  -- The destination
  local dest = Route.dest
  if dest then
    local px, py = Map.toScreen(dest.x, dest.z)
    local rr = D.px(7)
    D.triangle(px - rr * 0.62, py - rr * 1.3, px + rr * 0.62, py - rr * 1.3, px, py, S.yellow)
    D.circle(px, py - rr * 1.9, rr, S.yellow)
    D.circle(px, py - rr * 1.9, rr * 0.42, S.onLight)
  end

  -- The player's car: an arrow the way it faces
  if Map.hasCar then
    local px, py = Map.toScreen(Map.carX, Map.carZ)
    local rr = clamp(D.px(9), 6, 16)
    Icon.arrow(px, py, rr + D.px(2.5), Map.carAngle - Map.angle, S.carEdge)
    Icon.arrow(px, py + D.px(0.5), rr, Map.carAngle - Map.angle, S.carFill)
  end
  Win.popClip()

  -- State of the map
  local message = nil
  if not Net.base then message = t.noServer
  elseif Info.state == 'failed' then message = t.noServer
  elseif Graph.state == 'absent' then message = t.noMap
  elseif Graph.state == 'failed' then message = t.mapFailed
  elseif Graph.state ~= 'ready' and Graph.count == 0 then message = t.loading end
  if message then
    local font = D.fText('Medium')
    local w = D.measure(message, 14, font) + D.px(24)
    local cx, cy = (x1 + x2) / 2, y1 + (y2 - y1) * 0.36
    D.rect(cx - w / 2, cy - D.px(15), cx + w / 2, cy + D.px(15), S.surfaceStrong, D.px(S.radius))
    D.text(message, 14, cx, cy + D.px(5), S.soft, font, 0)
  end

  local top, bottom = y1, y2
  if Guide.active then
    Win.drawGuidance(x1, top, x2, top + D.px(S.guideH), false)
    top = top + D.px(S.guideH)
  end
  top = top + Win.drawCaption(x1, top, x2)
  if Route.dest and not Guide.active then
    Win.drawRouteBar(x1, bottom - D.px(S.barH), x2, bottom)
    bottom = bottom - D.px(S.barH)
  elseif Guide.active then
    local w = Win.pillWidth(t.stopGuide, 12.5)
    if Win.pill(t.stopGuide, x2 - w - D.px(8), bottom - D.px(32), x2 - D.px(8), bottom - D.px(8), nil, 12.5) then Guide.stop(true) end
  end

  -- Scale bar and north
  local metres, pixels = Map.scaleBar(D.px(84))
  local sx, sy = x1 + D.px(10), bottom - D.px(10)
  local figure, unit = fmtDist(metres)
  D.rect(sx - D.px(5), sy - D.px(20), sx + pixels + D.px(5), sy + D.px(5), S.surface, D.px(2))
  D.polyline({ sx, sy - D.px(5), sx, sy, sx + pixels, sy, sx + pixels, sy - D.px(5) }, S.soft, math.max(1, D.px(1.5)))
  D.text(figure .. ' ' .. unit, 11.5, sx + pixels / 2, sy - D.px(5), S.soft, D.fNum('Medium'), 0)
  -- North: the arrow points to it, the letter sits at its tail
  local nx, ny = x2 - D.px(22), top + D.px(22)
  local dirX, dirY = -Map.sin, -Map.cos
  D.circle(nx, ny, D.px(15), S.surface)
  Icon.arrow(nx + dirX * D.px(5), ny + dirY * D.px(5), D.px(6), -Map.angle, S.red)
  D.text('N', 10, nx - dirX * D.px(6.5), ny - dirY * D.px(6.5) + D.px(3.6), S.soft, D.fNum('Bold'), 0)

  Win.drawToast(x1, bottom, x2)
  return top, bottom
end

-- A scrolled list inside the window: rows are laid from y1 - scroll; returns the top of the first row and a function
-- to close the list with the height of its content (the wheel then scrolls it)
function Win.beginList(key, x1, y1, x2, y2)
  Win.scroll[key] = Win.scroll[key] or 0
  Win.pushClip(x1, y1, x2, y2)
  Win.clipTop, Win.clipBottom = y1, y2
  return y1 - Win.scroll[key]
end

function Win.endList(key, x1, y1, x2, y2, contentHeight)
  Win.popClip()
  Win.clipTop, Win.clipBottom = nil, nil
  local view = y2 - y1
  local max = math.max(0, contentHeight - view)
  local m = Win.mouse
  if m.wheel ~= 0 and Win.inside(x1, y1, x2, y2) then
    Win.scroll[key] = Win.scroll[key] - m.wheel * D.px(S.rowH) * 1.5
    m.wheel = 0
  end
  Win.scroll[key] = clamp(Win.scroll[key], 0, max)
  if max > 0 then
    -- Where the list is
    local bar = math.max(D.px(18), view * view / contentHeight)
    local at = y1 + (view - bar) * Win.scroll[key] / max
    D.rect(x2 - D.px(4), at, x2 - D.px(1), at + bar, rgbm(1, 1, 1, 0.22), D.px(1.5))
  end
end

-- The landmarks of the list: of the type chosen, with the search's text in a name; parking areas first, then
-- stations, then the rest, each in the server's order. Made again only when the choice changes
local TYPE_ORDER = { PA = 1, ST = 2, SP = 3 }
function Win.landmarkList()
  local cache = Win.listCache
  if cache and cache.filter == Win.filter and cache.query == Win.query and cache.source == Info.landmarks then return cache.list end
  local list = {}
  local query = Win.query:lower()
  for _, l in ipairs(Info.landmarks) do
    local matches = Win.filter == 'all' or l.type == Win.filter
    if matches and query ~= '' then
      matches = (tostring(l.ja or '') .. ' ' .. tostring(l.en or '') .. ' ' .. l.group):lower():find(query, 1, true) ~= nil
    end
    if matches then list[#list + 1] = l end
  end
  table.sort(list, function(a, b)
    local oa, ob = TYPE_ORDER[a.type] or 4, TYPE_ORDER[b.type] or 4
    if oa ~= ob then return oa < ob end
    return a.id < b.id
  end)
  Win.listCache = { filter = Win.filter, query = Win.query, source = Info.landmarks, list = list }
  return list
end

function Win.drawLandmarks(x1, y1, x2, y2)
  local t = tr()
  -- Types to show, and the search typed in the menu entry
  local cy = y1 + D.px(17)
  local cx = x1 + D.px(8)
  for _, key in ipairs(Win.filters) do
    local label = key == 'all' and t.all or key
    local w = D.measure(label, 12.5, D.fText('SemiBold')) + D.px(18)
    if Win.pill(label, cx, cy - D.px(11), cx + w, cy + D.px(11), Win.filter == key and 'light' or nil, 12.5) then
      Win.filter = key
      Win.scroll.landmarks = 0
    end
    cx = cx + w + D.px(5)
  end
  if Win.query ~= '' then
    local label = t.search .. ': ' .. Win.query
    D.clip(label, 12.5, cx + D.px(6), cy + D.px(4.5), x2 - D.px(8), S.label, D.fFor(label, 'Medium'))
  end
  local top = y1 + D.px(34)
  local list = Win.landmarkList()
  if #list == 0 then
    D.text(t.noLandmarks, 14, (x1 + x2) / 2, top + D.px(40), S.label, D.fText('Medium'), 0)
    Win.drawToast(x1, y2, x2)
    return
  end
  local rowH = D.px(S.rowH)
  local y = Win.beginList('landmarks', x1, top, x2, y2)
  local canTeleport = Tele.available()
  for _, l in ipairs(list) do
    if y + rowH > top and y < y2 then
      local over = Win.inside(x1, y, x2, y + rowH) and Win.mouse.y >= top and not Win.drag
      if over then D.rect(x1 + D.px(4), y + 1, x2 - D.px(6), y + rowH - 1, rgbm(1, 1, 1, 0.05), D.px(3)) end
      Icon.landmark(l.type, x1 + D.px(20), y + rowH / 2, D.px(l.type == 'SP' and 6 or 9))
      local bx = x2 - D.px(12)
      local bh = D.px(24)
      if canTeleport then
        local w = Win.pillWidth(t.teleport, 12)
        if Win.pill(t.teleport, bx - w, y + rowH / 2 - bh / 2, bx, y + rowH / 2 + bh / 2, nil, 12) then Tele.ask(l.id) end
        bx = bx - w - D.px(5)
      end
      local w = Win.pillWidth(t.guideTo, 12)
      if Win.pill(t.guideTo, bx - w, y + rowH / 2 - bh / 2, bx, y + rowH / 2 + bh / 2, 'light', 12) then
        Route.setLandmark(l)
        Win.panel = nil
        Map.recentre()
      end
      bx = bx - w - D.px(8)
      local label = nameOf(l) or l.group
      local distance = ''
      if Map.hasCar then
        local dx, dz = l.x - Map.carX, l.z - Map.carZ
        local figure, unit = fmtDist(math.sqrt(dx * dx + dz * dz))
        distance = figure .. ' ' .. unit
      end
      local dw = distance ~= '' and D.measure(distance, 12.5, D.fNum('Medium')) or 0
      D.clip(label, 14, x1 + D.px(38), y + rowH / 2 + D.px(5), bx - dw - D.px(10), S.text, D.fFor(label, 'Medium'))
      if distance ~= '' then D.text(distance, 12.5, bx, y + rowH / 2 + D.px(4.5), S.label, D.fNum('Medium'), 1) end
    end
    y = y + rowH
  end
  Win.endList('landmarks', x1, top, x2, y2, #list * rowH)
  Win.drawToast(x1, y2, x2)
end

function Win.drawRadio(x1, y1, x2, y2)
  local t = tr()
  if not Radio.allowed() then
    D.text(t.noRadio, 14, (x1 + x2) / 2, y1 + D.px(60), S.label, D.fText('Medium'), 0)
    return
  end
  -- What plays: station, state, what the stream says about itself; play or stop; volume
  local headH = D.px(64)
  D.rect(x1, y1, x2, y1 + headH, rgbm(1, 1, 1, 0.04))
  local playing = Radio.state == 'playing' or Radio.state == 'connecting' or Radio.state == 'silent'
  local bx, by, br = x1 + D.px(28), y1 + D.px(24), D.px(15)
  local _, clicked = Win.hit(bx - br, by - br, bx + br, by + br)
  D.circle(bx, by, br, playing and S.cellLight or S.blue)
  if playing then Icon.stop(bx, by, br * 0.5, S.onLight) else Icon.play(bx, by, br * 0.5, S.text) end
  local stations = Radio.list()
  if clicked then
    if playing then
      Radio.stop()
    else
      -- The station of last time, else the first of the list
      local pick = stations[1]
      for _, s in ipairs(stations) do
        if s.url == opts.station then pick = s end
      end
      if pick then Radio.play(pick) end
    end
  end
  local meta = Radio.url and Radio.meta[Radio.url] or nil
  local title = Radio.name or t.radio
  local state = Radio.state == 'playing' and t.nowPlaying or Radio.state == 'connecting' and t.connecting or Radio.state == 'silent' and t.noSound
    or Radio.state == 'failed' and t.noPlayer or t.stopped
  if opts.streamer then state = t.streamerOn end
  if Radio.state == 'playing' and meta and (meta.description or meta.name) then state = tostring(meta.description or meta.name) end
  local tx = bx + br + D.px(12)
  D.clip(title, 15, tx, y1 + D.px(22), x2 - D.px(10), S.text, D.fFor(title, 'SemiBold'))
  D.clip(state, 12.5, tx, y1 + D.px(40), x2 - D.px(10), opts.streamer and S.yellow or S.label, D.fFor(state, 'Medium'))
  local volume = Win.slider('radioVol', tx, y1 + D.px(53), x2 - D.px(60), opts.radioVol)
  if volume then setOption('radioVol', volume) end
  D.text(string.format('%d%%', math.floor(opts.radioVol * 100 + 0.5)), 12, x2 - D.px(12), y1 + D.px(57), S.label, D.fNum('Medium'), 1)

  local top = y1 + headH
  local footH = D.px(34)
  local bottom = y2 - footH
  local rowH = D.px(S.rowH)
  local y = Win.beginList('radio', x1, top, x2, bottom)
  for _, s in ipairs(stations) do
    if y + rowH > top and y < bottom then
      local current = Radio.url == s.url and Radio.state ~= 'stopped'
      local bh = D.px(24)
      local rx = x2 - D.px(12)
      if s.user then
        if select(2, Win.hit(rx - bh, y + rowH / 2 - bh / 2, rx, y + rowH / 2 + bh / 2)) then
          if current then Radio.stop() end
          Stations.remove(s.url)
        end
        Icon.close(rx - bh / 2, y + rowH / 2, bh * 0.18, S.dim)
        rx = rx - bh - D.px(4)
      end
      local over, pressed = Win.hit(x1 + D.px(4), y + 1, rx, y + rowH - 1)
      if current or over then D.rect(x1 + D.px(4), y + 1, x2 - D.px(6), y + rowH - 1, current and rgbm(1, 1, 1, 0.10) or rgbm(1, 1, 1, 0.05), D.px(3)) end
      if pressed then
        if current then Radio.stop() else Radio.play(s) end
      end
      if current then Icon.stop(x1 + D.px(20), y + rowH / 2, D.px(5), S.blue) else Icon.play(x1 + D.px(20), y + rowH / 2, D.px(5), S.soft) end
      local tag = s.user and t.mine or t.preset
      local tw = D.measure(tag, 11.5, D.fText('Medium'))
      D.clip(s.name, 14, x1 + D.px(36), y + rowH / 2 + D.px(5), rx - tw - D.px(14), S.text, D.fFor(s.name, 'Medium'))
      D.text(tag, 11.5, rx - D.px(4), y + rowH / 2 + D.px(4), S.dim, D.fText('Medium'), 1)
    end
    y = y + rowH
  end
  Win.endList('radio', x1, top, x2, bottom, #stations * rowH)

  -- Streamer mode, and adding a station from the clipboard (typing one: the menu entry)
  D.rect(x1, bottom, x2, bottom + 1, S.hairSoft)
  local cy = bottom + footH / 2
  D.text(t.streamer, 12.5, x1 + D.px(12), cy + D.px(4.5), S.soft, D.fText('Medium'))
  local sw = x1 + D.px(12) + D.measure(t.streamer, 12.5, D.fText('Medium')) + D.px(50)
  if Win.switch(sw, cy, opts.streamer) then setOption('streamer', not opts.streamer) end
  if ui.getClipboardText then
    local w = Win.pillWidth(t.paste, 12)
    if Win.pill(t.paste, x2 - w - D.px(10), cy - D.px(12), x2 - D.px(10), cy + D.px(12), nil, 12) then
      local text = try(ui.getClipboardText)
      local ok, reason = Stations.add('', type(text) == 'string' and text or '')
      Win.say(ok and t.added or reason == 'full' and t.full or t.badUrl, ok)
    end
  else
    D.clip(t.addHint, 11.5, sw + D.px(12), cy + D.px(4), x2 - D.px(8), S.dim, D.fText())
  end
  Win.drawToast(x1, bottom, x2)
end

-- Diagnostics ----------------------------------------------------------------------------------------------------------
-- What can only be found out in the game (does a click go through to the game, how soon a clip sounds, which stream
-- formats play, which way a teleported car faces, do the options persist), as lines the player can copy and send us.

local Diag = { streams = {}, copiedAt = -100, copiedHow = nil, media = 'not asked' }

-- Whether Windows can play media at all here (CSP answers later)
function Diag.askMedia()
  if Diag.media ~= 'not asked' then return end
  Diag.media = 'unknown'
  local ask = ui.MediaPlayer and try(function() return ui.MediaPlayer.supportedAsync end)
  if ask then
    Diag.media = 'asked'
    pcall(ask, function(supported) Diag.media = supported and 'supported' or 'not supported' end)
  end
end

Diag.apis = {
  { 'web.get', function() return type(web) == 'table' and web.get end },
  { 'stringify.parse', function() return type(stringify) == 'table' and stringify.parse end },
  { 'ui.MediaPlayer', function() return ui.MediaPlayer end },
  { 'ui.ExtraCanvas', function() return ui.ExtraCanvas end },
  { 'ui.drawImageQuad', function() return ui.drawImageQuad end },
  { 'ui.pushClipRect', function() return ui.pushClipRect end },
  { 'ui.mousePos', function() return ui.mousePos end },
  { 'ui.mouseWheel', function() return ui.mouseWheel end },
  { 'ui.captureMouse', function() return ui.captureMouse end },
  { 'ui.transparentWindow', function() return ui.transparentWindow end },
  { 'ui.inputText', function() return ui.inputText end },
  { 'ui.registerOnlineExtra', function() return ui.registerOnlineExtra end },
  { 'ui.setClipboardText', function() return ui.setClipboardText or ac.setClipboardText end },
  { 'ui.getClipboardText', function() return ui.getClipboardText end },
  { 'ac.storage', function() return ac.storage end },
  { 'ac.ControlButton', function() return ac.ControlButton end },
  { 'ac.getCompassAngle', function() return ac.getCompassAngle end },
  { 'physics.setCarPosition', function() return type(physics) == 'table' and physics.setCarPosition end },
  { 'physics.disableCarCollisions', function() return type(physics) == 'table' and physics.disableCarCollisions end },
  { 'os.preciseClock', function() return os.preciseClock end },
}

-- The streams to try: the server's stations and test addresses, then the player's own. One the server relays is tried
-- three ways: as it is, and through the server as AAC and as MP3 (which of them the media player plays)
function Diag.streamList()
  local list = {}
  local relay = Info.data and type(Info.data.radioRelay) == 'table' and Info.data.radioRelay or {}
  local function add(s)
    if s.relay == nil and not (relay.mode == 'any' and Radio.isHls(s.url)) then
      list[#list + 1] = s
      return
    end
    list[#list + 1] = { name = s.name .. ' (direct)', url = s.url .. '#relay-none', relay = s.relay }
    for _, format in ipairs(type(relay.formats) == 'table' and relay.formats or {}) do
      if format == 'aac' or format == 'mp3' then list[#list + 1] = { name = s.name .. ' (server ' .. format:upper() .. ')', url = s.url .. '#relay-' .. format, relay = s.relay } end
    end
  end
  for _, s in ipairs(Info.radio) do add(s) end
  local tests = Info.data and Info.data.testStreams
  for _, s in ipairs(type(tests) == 'table' and tests or {}) do
    if type(s) == 'table' and Stations.valid(s.url) then add({ name = tostring(s.name or s.url), url = s.url, relay = tonumber(s.relay) }) end
  end
  for _, s in ipairs(Stations.list()) do add(s) end
  return list
end

function Diag.lines()
  local lines = {}
  local function add(...) lines[#lines + 1] = string.format(...) end
  local uiState = ac.getUI and ac.getUI() or {}
  add('ACG Navi v%d, CSP %s (%d), screen %dx%d, language %s', VERSION, tostring(try(ac.getPatchVersion) or '?'), patchCode(), Win.screenW, Win.screenH, lang)
  local have, missing = {}, {}
  for _, api in ipairs(Diag.apis) do
    local ok, present = pcall(api[2])
    if ok and present then have[#have + 1] = api[1] else missing[#missing + 1] = api[1] end
  end
  add('APIs: %d of %d; missing: %s', #have, #Diag.apis, #missing > 0 and table.concat(missing, ', ') or 'none')
  add('storage: %s, start #%d with these options (grows when they persist); window x %d y %d w %d', stored and 'yes' or 'no', opts.runs, opts.x, opts.y, opts.w)
  add('server: %s, info %s, key %s, requests %d (%d failed)', tostring(Net.base), Info.state, Net.hasKey and 'received' or 'not yet', Net.requests, Net.failures)
  if Info.state == 'ready' then
    add('info: official %s, teleport %s, players %s, voice %s, radio %d stations', tostring(Info.official), tostring(Info.teleport.mode), tostring(Info.features.players),
      Info.voice.available and (tostring(Info.voice.pack) .. ' ' .. tostring(Info.voice.format) .. ' ' .. tostring(Info.voice.clips) .. ' clips') or 'none', #Info.radio)
  end
  local gs = Graph.stats
  add('graph: %s, %d edges, %d vertices, %d bytes, received in %.0f ms, read in %.1f ms (longest line %.1f ms, %d lines)', Graph.state, Graph.count, Graph.vertices,
    gs.bytes, gs.receiveMs, gs.parseMs, gs.parseMaxMs, gs.lines)
  add('roads: %.2f ms a frame, %s, %d vertices drawn, clip %s', Map.drawMs,
    Canvas.active() and string.format('canvas (%d renders, %d px)', Canvas.renders, Canvas.size) or (Canvas.failed and 'direct (canvas failed)' or 'direct'),
    Map.drawn, D.canClip and 'yes' or 'no')
  add('mouse: capture %s%s, clicks in the window %d, wheel %d, wantCaptureMouse %s', opts.capture, Win.captureBroken and ' (window capture failed)' or '', Win.clicks, Win.wheels,
    tostring(uiState.wantCaptureMouse))
  add('media players: %s (Media Foundation: %s)', ui.MediaPlayer and 'yes' or 'no', Diag.media)
  add('voice: %s%s, sentences %s, played %d, last start %s, failures %d', Voice.state, Voice.suspect and ' (no sound reported)' or '', opts.join and 'joined' or 'clip by clip', Voice.played,
    Voice.latencyMs and string.format('%.0f ms after play()', Voice.latencyMs) or 'not measured', Voice.failures)
  add('chime: %s, %s, played %d', opts.chime and 'on' or 'off', Chime.player == false and 'no player' or not Chime.url() and 'none from the server'
    or Chime.loaded and 'loaded' or 'not loaded', Chime.played)
  add('radio: %s%s', Radio.state, Radio.heardAfter and Radio.state == 'playing' and string.format(', heard after %.1f s', Radio.heardAfter) or '')
  local relay = Info.data and type(Info.data.radioRelay) == 'table' and Info.data.radioRelay
  if relay then
    add('radio relay: %s, formats %s, default %s', tostring(relay.mode), type(relay.formats) == 'table' and table.concat(relay.formats, ' ') or '-', tostring(relay.format))
  end
  for _, s in ipairs(Diag.streamList()) do
    local result = Diag.streams[s.url]
    add('stream %s (%s): %s', s.name, s.url, result and (result.state .. (result.seconds and string.format(' after %.1f s', result.seconds) or '')) or 'not tested')
  end
  local compass = tonumber(try(ac.getCompassAngle, vec3(0, 0, -1)))
  add('teleport: direction sign %d, compass of -z %s, last %s', cfg.directionSign, compass and string.format('%.0f', compass) or 'unknown',
    Tele.last and (Tele.last.facing and string.format('faces %s (dot %.2f)', Tele.last.facing, Tele.last.dot) or 'moved, not checked yet') or 'none')
  add('route: %d requests, state %s, last %s', Route.sent, Route.state, tostring(Route.lastUrl))
  return lines
end

function Diag.copy()
  local text = table.concat(Diag.lines(), '\n')
  local set = ui.setClipboardText or ac.setClipboardText
  if set and pcall(set, text) then
    Diag.copiedHow = 'clipboard'
  else
    if ac.log then pcall(ac.log, 'ACG Navi diagnostics:\n' .. text) end
    Diag.copiedHow = 'log'
  end
  Diag.copiedAt = now
end

function Win.drawDiagnostics(x1, y1, x2, y2)
  local t = tr()
  Diag.askMedia()
  -- Switches for comparing in the game, then the streams to try, then the lines
  local cy = y1 + D.px(17)
  local cx = x1 + D.px(8)
  local function button(label, style)
    local w = D.measure(label, 12, D.fFor(label, 'SemiBold')) + D.px(16)
    if cx + w > x2 - D.px(8) and cx > x1 + D.px(8) then cx, cy = x1 + D.px(8), cy + D.px(27) end
    local clicked = Win.pill(label, cx, cy - D.px(11), cx + w, cy + D.px(11), style, 12)
    cx = cx + w + D.px(5)
    return clicked
  end
  if button(now - Diag.copiedAt < 2 and (Diag.copiedHow == 'log' and t.copyLog or t.copied) or t.copy, 'light') then Diag.copy() end
  if button('canvas: ' .. (opts.canvas and 'on' or 'off')) then setOption('canvas', not opts.canvas) end
  if button('mouse: ' .. opts.capture) then
    setOption('capture', opts.capture == 'flag' and 'window' or opts.capture == 'window' and 'off' or 'flag')
    Win.captureBroken = false
  end
  if button('voice: ' .. (opts.join and 'joined' or 'clips')) then setOption('join', not opts.join) end
  if button(t.voice .. ' ' .. t.test) then
    Voice.say({ clips = { 'dist.500m', 'br.fork', 'dir.right' }, fallback = { 'sys.start' }, urgent = true, tag = 'test' })
  end
  local top = cy + D.px(18)
  local lineH = D.px(18)
  local streams = Diag.streamList()
  local lines = Diag.lines()
  local y = Win.beginList('diag', x1, top, x2, y2)
  for _, s in ipairs(streams) do
    if y + lineH + D.px(6) > top and y < y2 then
      local result = Diag.streams[s.url]
      local w = Win.pillWidth(t.test, 11.5)
      if Win.pill(t.test, x1 + D.px(8), y + D.px(2), x1 + D.px(8) + w, y + lineH + D.px(4), nil, 11.5) then Radio.startTest(s, Diag.streams) end
      local label = s.name .. ': ' .. (result and (result.state .. (result.seconds and string.format(' %.1f s', result.seconds) or '')) or '-')
      D.clip(label, 12, x1 + D.px(14) + w, y + lineH * 0.5 + D.px(7), x2 - D.px(8), result and result.state == 'plays' and S.green or S.soft, D.fFor(label, 'Medium'))
    end
    y = y + lineH + D.px(6)
  end
  for _, line in ipairs(lines) do
    if y + lineH > top and y < y2 then D.clip(line, 11.5, x1 + D.px(8), y + lineH * 0.5 + D.px(4), x2 - D.px(8), S.soft, D.font(S.fontText, 'Regular')) end
    y = y + lineH
  end
  Win.endList('diag', x1, top, x2, y2, #streams * (lineH + D.px(6)) + #lines * lineH + D.px(6))
end

function Win.drawSettings(x1, y1, x2, y2)
  local t = tr()
  local rowH = D.px(S.rowH)
  local rows = 10
  local y = Win.beginList('settings', x1, y1, x2, y2)
  local top = y
  local right = x2 - D.px(14)
  local function label(text, value)
    D.text(text, 14, x1 + D.px(14), y + rowH / 2 + D.px(5), S.text, D.fText('Medium'))
    if value then D.text(value, 12.5, right - D.px(150), y + rowH / 2 + D.px(4.5), S.label, D.fNum('Medium'), 1) end
    D.rect(x1 + D.px(10), y + rowH - 1, x2 - D.px(10), y + rowH, S.hairSoft)
  end
  local function toggle(text, key)
    label(text)
    if Win.switch(right, y + rowH / 2, opts[key]) then setOption(key, not opts[key]) end
    y = y + rowH
  end
  local function choice(text, key, values, names)
    label(text)
    local bx = right
    for i = #values, 1, -1 do
      local w = D.measure(names[i], 12.5, D.fFor(names[i], 'SemiBold')) + D.px(18)
      if Win.pill(names[i], bx - w, y + rowH / 2 - D.px(12), bx, y + rowH / 2 + D.px(12), opts[key] == values[i] and 'light' or nil, 12.5) then setOption(key, values[i]) end
      bx = bx - w - D.px(3)
    end
    y = y + rowH
  end
  local function level(text, key)
    label(text, string.format('%d%%', math.floor(opts[key] * 100 + 0.5)))
    local value = Win.slider(key, right - D.px(138), y + rowH / 2, right - D.px(6), opts[key])
    if value then setOption(key, value) end
    y = y + rowH
  end

  toggle(t.voice, 'voice')
  if not opts.voice and (Voice.current or #Voice.queue > 0) and Voice.speaking then Voice.clear() end
  toggle(t.chime, 'chime')
  level(t.voiceVol, 'voiceVol')
  level(t.radioVol, 'radioVol')
  choice(t.mapMode, 'mode', { 'north', 'heading' }, { t.north, t.heading })
  choice(t.units, 'units', { 'km', 'mi' }, { 'km', 'mi' })
  toggle(t.cautions, 'cautions')
  toggle(t.strip, 'strip')
  toggle(t.streamer, 'streamer')

  -- The voice: which pack speaks, or why nothing is spoken
  local voice = Voice.suspect and t.voiceFailed or Voice.state == 'ready' and (tostring(Info.voice.name or Info.voice.pack) ..
    (Info.voice.credit and Info.voice.credit ~= '' and ('  ' .. t.voiceCredit(Info.voice.credit)) or '')) or t.voiceNone
  D.clip(voice, 12.5, x1 + D.px(14), y + rowH / 2 + D.px(4.5), x2 - D.px(10), (Voice.suspect or Voice.state ~= 'ready') and S.yellow or S.label, D.fFor(voice, 'Medium'))
  y = y + rowH

  local w1, w2 = Win.pillWidth(t.reset), Win.pillWidth(t.diagnostics)
  if Win.pill(t.reset, x1 + D.px(14), y + D.px(6), x1 + D.px(14) + w1, y + D.px(32)) then
    for _, key in ipairs(RESETTABLE) do setOption(key, OPTION_DEFAULTS[key]) end
    Map.span = opts.span
  end
  if Win.pill(t.diagnostics, right - w2, y + D.px(6), right, y + D.px(32)) then Win.panel = 'diag' end
  y = y + D.px(40)
  Win.endList('settings', x1, y1, x2, y2, y - top)
  return rows
end

Win.titleItems = { { 'settings', Icon.sliders }, { 'radio', Icon.radio }, { 'landmarks', Icon.flag } }
Win.filters = { 'all', 'PA', 'ST', 'SP' }
Win.panels = {
  landmarks = { title = 'landmarks', draw = Win.drawLandmarks },
  radio = { title = 'radio', draw = Win.drawRadio },
  settings = { title = 'settings', draw = Win.drawSettings },
  diag = { title = 'diagnostics', draw = Win.drawDiagnostics },
}

-- Where the window is and how big, from the stored place and width (in pixels of a 1080p screen) and the screen
function Win.layout()
  local uiState = ac.getUI()
  local W, H = uiState.windowSize.x, uiState.windowSize.y
  Win.screenW, Win.screenH = W, H
  local scr = clamp(H / 1080, 0.7, 2.5)
  Win.scr = scr
  local w = clamp(opts.w * scr, S.winMin * scr, math.max(S.winMin * scr, math.min(S.winMax * scr, W - 8)))
  local h = w * 9 / 16
  if h > H - 8 then
    h = H - 8
    w = h * 16 / 9
  end
  local x = (opts.x >= 0 and opts.x or S.winX) * scr
  local y = (opts.y >= 0 and opts.y or S.winY) * scr
  Win.w, Win.h = math.floor(w + 0.5), math.floor(h + 0.5)
  Win.x = math.floor(clamp(x, 0, math.max(0, W - Win.w)) + 0.5)
  Win.y = math.floor(clamp(y, 0, math.max(0, H - Win.h)) + 0.5)
  D.sc = scr * clamp(opts.w / S.winW, 0.82, 1.35)
end

-- A button of the title strip, x2 its right end: returns clicked and its left end
function Win.titleButton(icon, x2, y1, h, active)
  local w = D.px(S.button)
  local x1 = x2 - w
  local over, clicked = Win.hit(x1, y1, x2, y1 + h)
  if over then D.rect(x1, y1 + D.px(3), x2, y1 + h - D.px(3), rgbm(1, 1, 1, 0.10), D.px(3)) end
  icon((x1 + x2) / 2, y1 + h / 2, D.px(5.5), active and S.text or S.soft)
  if active then D.rect(x1 + D.px(5), y1 + h - D.px(3), x2 - D.px(5), y1 + h - D.px(1), S.blue, D.px(1)) end
  return clicked, x1
end

function Win.drawWindow()
  local t = tr()
  local x1, y1, x2, y2 = Win.x, Win.y, Win.x + Win.w, Win.y + Win.h
  local titleH = D.px(S.titleH)
  D.rect(x1, y1, x2, y2, S.panel, D.px(S.radius))
  D.rect(x1, y1, x2, y1 + titleH, S.title, D.px(S.radius), CF.Top)

  -- Title strip: buttons from the right; what is left of it moves the window
  local bx = x2 - D.px(3)
  local clicked
  clicked, bx = Win.titleButton(Icon.close, bx, y1, titleH, false)
  if clicked then Win.setOpen(false) end
  for _, item in ipairs(Win.titleItems) do
    local key = item[1]
    clicked, bx = Win.titleButton(item[2], bx, y1, titleH, Win.panel == key or (key == 'settings' and Win.panel == 'diag'))
    if clicked then Win.panel = Win.panel ~= key and key or nil end
  end
  if not Win.panel then
    clicked, bx = Win.titleButton(Icon.plus, bx, y1, titleH, false)
    if clicked then Map.zoom(1.5) end
    clicked, bx = Win.titleButton(Icon.minus, bx, y1, titleH, false)
    if clicked then Map.zoom(1 / 1.5) end
    clicked, bx = Win.titleButton(Icon.mode, bx, y1, titleH, false)
    if clicked then setOption('mode', opts.mode == 'heading' and 'north' or 'heading') end
    clicked, bx = Win.titleButton(Icon.here, bx, y1, titleH, Map.follow)
    if clicked then Map.recentre() end
  end

  local tx = x1 + D.px(12)
  local panel = Win.panel and Win.panels[Win.panel]
  local title = panel and t[panel.title] or t.title
  if panel then
    local over, back = Win.hit(x1, y1, x1 + D.px(30), y1 + titleH)
    Icon.back(x1 + D.px(15), y1 + titleH / 2, D.px(5), over and S.text or S.soft)
    if back then Win.panel = Win.panel == 'diag' and 'settings' or nil end
    tx = x1 + D.px(30)
  end
  D.clip(title, S.sizeTitle, tx, y1 + titleH / 2 + D.px(5.4), bx - D.px(6), S.text, D.fFor(title, 'SemiBold'))
  local titleEnd = bx

  -- Body: the map, or a list over it
  local by1 = y1 + titleH
  if Win.panel and Win.panels[Win.panel] then
    D.rect(x1, by1, x2, y2, S.panel, D.px(S.radius), CF.Bottom)
    Win.panels[Win.panel].draw(x1, by1, x2, y2)
  else
    local top, bottom = Win.drawMap(x1, by1, x2, y2)
    Win.mapTop, Win.mapBottom = top, bottom
  end
  D.frame(x1, y1, x2, y2, S.hair, D.px(S.radius))

  -- The grip to size the window by
  local g = D.px(S.grip)
  for i = 1, 3 do
    local o = g * i / 4
    D.line(x2 - o - D.px(2), y2 - D.px(3), x2 - D.px(3), y2 - o - D.px(2), rgbm(1, 1, 1, 0.35), math.max(1, D.px(1.2)))
  end

  -- What is left of the click: the grip, the strip, the map
  local m = Win.mouse
  if m.clicked and not Win.drag and Win.inside(x1, y1, x2, y2) then
    if Win.inside(x2 - g, y2 - g, x2, y2) then
      Win.drag = 'size'
    elseif Win.inside(x1, y1, titleEnd, y1 + titleH) then
      Win.drag = 'move'
      Win.grabX, Win.grabY = m.x - x1, m.y - y1
    elseif not Win.panel and Win.inside(x1, Win.mapTop or by1, x2, Win.mapBottom or y2) then
      Win.drag = 'map'
      Win.press = { x = m.x, y = m.y, at = now, moved = 0, lastX = m.x, lastY = m.y }
    end
    m.clicked = false
  end
  if not Win.panel and m.wheel ~= 0 and Win.inside(x1, by1, x2, y2) then
    Map.zoom(1.2 ^ clamp(m.wheel, -4, 4), m.x, m.y)
    m.wheel = 0
  end
end

-- Dragging: the window by its strip, its size by the grip, the map, a volume
function Win.dragging()
  local m = Win.mouse
  local scr = Win.scr
  if Win.drag == 'move' then
    setOption('x', clamp((m.x - Win.grabX) / scr, 0, (Win.screenW - Win.w) / scr))
    setOption('y', clamp((m.y - Win.grabY) / scr, 0, (Win.screenH - Win.h) / scr))
  elseif Win.drag == 'size' then
    -- 16:9 whatever the pointer does: the wider of what its x and its y ask for
    local w = math.max(m.x - Win.x, (m.y - Win.y) * 16 / 9)
    setOption('w', clamp(w / scr, S.winMin, math.min(S.winMax, (Win.screenW - Win.x) / scr, (Win.screenH - Win.y) * 16 / 9 / scr)))
  elseif Win.drag == 'map' and Win.press then
    local p = Win.press
    local dx, dy = m.x - p.lastX, m.y - p.lastY
    p.moved = p.moved + math.abs(dx) + math.abs(dy)
    p.lastX, p.lastY = m.x, m.y
    -- A few pixels of shaking are a click, not a drag
    if p.moved > 5 then
      if not p.panning then
        p.panning = true
        dx, dy = m.x - p.x, m.y - p.y
      end
      if dx ~= 0 or dy ~= 0 then Map.pan(dx, dy) end
    end
  end
  if not m.down then
    if Win.drag == 'map' and Win.press and not Win.press.panning and now - Win.press.at < 0.6 then
      -- A click on the map: the destination, where the server has routes
      if Info.state == 'ready' and Info.features.routes ~= false then
        local wx, wz = Map.toWorld(Win.press.x, Win.press.y)
        Route.setPin(wx, wz)
      end
    end
    Win.drag, Win.press = nil, nil
  end
end

-- The game must not act on what the mouse does over the window: CSP's flag for that, or (to be tried on the
-- diagnostics page) a window of CSP's UI over ours that takes the clicks
function Win.capture()
  if opts.capture == 'off' then return end
  if not (Win.hover or Win.drag) then return end
  try(ui.captureMouse, true)
  if opts.capture == 'window' and not Win.captureBroken and ui.transparentWindow and ui.invisibleButton then
    local size = vec2(Win.w, Win.h)
    local ok, err = pcall(ui.transparentWindow, '##acgNaviCapture', vec2(Win.x, Win.y), size, true, true, function()
      ui.invisibleButton('##acgNaviHit', size)
    end)
    if not ok then
      Win.captureBroken = true
      logOnce('capture', 'no input window: ' .. tostring(err))
    end
  end
end

function Win.draw()
  local sim = ac.getSim()
  if sim and (sim.isReplayActive or sim.isInMainMenu) then return end
  Win.layout()
  Win.readMouse()
  if Win.open then
    Win.hover = Win.inside(Win.x, Win.y, Win.x + Win.w, Win.y + Win.h)
    if Win.drag then Win.dragging() end
    -- Outside the window nothing of it reacts
    if not Win.hover and not Win.drag then Win.mouse.clicked, Win.mouse.wheel = false, 0 end
    if Win.mouse.clicked then Win.clicks = Win.clicks + 1 end
    Win.drawWindow()
    Win.capture()
    return
  end
  Win.hover, Win.drag = false, nil
  if not opts.strip then return end
  -- Closed: while guiding, the next manoeuvre in a strip where the window would be; what is said under it
  D.sc = Win.scr
  local x, y = Win.x, Win.y
  local w = D.px(S.stripW)
  if Guide.active then
    Win.mouse.clicked = false
    Win.drawGuidance(x, y, x + w, y + D.px(S.guideH), true)
    y = y + D.px(S.guideH) + D.px(2)
  end
  if Guide.active or now - Guide.arrivedAt < 8 then Win.drawCaption(x, y, x + w) end
end

-- The entry in CSP's online extras menu: opens the window, and holds what needs typing (CSP's own UI): the key, the
-- search of the landmark list, a radio station's address
local Menu = { remove = nil, lastCall = -100, name = '', url = '', message = nil }

function Menu.draw()
  local t = tr()
  -- The entry was just chosen: the window opens
  if now - Menu.lastCall > 0.5 then Win.setOpen(true) end
  Menu.lastCall = now
  if ui.checkbox then
    if ui.checkbox(t.show, Win.open) then Win.setOpen(not Win.open) end
  end
  if toggleKey then
    if ui.text then ui.text(t.key) end
    if ui.sameLine then ui.sameLine() end
    if not pcall(function() toggleKey:control(vec2(140, 0)) end) and ui.text then ui.text('Alt + N') end
  elseif toggleShortcut and ui.text then
    ui.text(t.key .. ': Alt + N')
  end
  if not ui.inputText or not ui.text then return false end
  if ui.separator then ui.separator() end
  ui.text(t.landmarks .. ': ' .. t.search)
  local query = ui.inputText('##acgNaviQuery', Win.query)
  if type(query) == 'string' and query ~= Win.query then
    Win.query = utf8cut(query, 60)
    Win.scroll.landmarks = 0
  end
  if not Radio.allowed() then return false end
  if ui.separator then ui.separator() end
  ui.text(t.addStation)
  local name = ui.inputText(t.stationName .. '##acgNaviName', Menu.name)
  if type(name) == 'string' then Menu.name = name end
  local url = ui.inputText(t.stationUrl .. '##acgNaviUrl', Menu.url)
  if type(url) == 'string' then Menu.url = url end
  if ui.button and ui.button(t.add .. '##acgNaviAdd') then
    local ok, reason = Stations.add(Menu.name, Menu.url)
    if ok then
      Menu.name, Menu.url, Menu.message = '', '', t.added
    else
      Menu.message = reason == 'full' and t.full or t.badUrl
    end
  end
  if Menu.message then ui.text(Menu.message) end
  return false
end

function Menu.register()
  if not ui.registerOnlineExtra then return end
  local t = tr()
  local flags = ui.OnlineExtraFlags and ui.OnlineExtraFlags.Tool or nil
  -- The names of CSP's icons are not all known here: the first of these that this CSP has
  local function iconNamed(name)
    local okIcon, value = pcall(function() return ui.Icons[name] end)
    return okIcon and value or nil
  end
  local icon = ui.Icons and (iconNamed('GPS') or iconNamed('Compass') or iconNamed('Navigation') or iconNamed('Settings')) or nil
  local ok, remove = pcall(ui.registerOnlineExtra, icon, { title = t.menuTitle, tooltip = t.menuTooltip }, nil, function()
    local okDraw, result = pcall(Menu.draw)
    if okDraw then return result == true end
    logOnce('menu', result)
    return false
  end, nil, flags)
  if ok and remove ~= nil and type(remove) ~= 'boolean' then Menu.remove = remove end
end

-- Online events (the same layouts as AssettoServer/Server/Navi/NaviTeleport.cs) -------------------------------------

local helloSent, helloTries, broken, failedFrames = -100, 0, false, 0

-- Declares an online event. nil on a CSP that can't (the navi then goes without what the event is for, the rest works)
local function onlineEvent(declare)
  local ok, event = pcall(declare)
  if ok then return event end
  logOnce('event', event)
  return nil
end

local helloEvent = onlineEvent(function()
  return ac.OnlineEvent({
    ac.StructItem.key('ACG_NaviHello'),
    version = ac.StructItem.byte(),
    state = ac.StructItem.byte(),
  }, function() end)
end)

local function sayHello(state)
  helloSent = now
  helloTries = helloTries + 1
  if helloEvent then pcall(helloEvent, { version = VERSION, state = state }) end
end

-- The player's key for the requests that are about this player (the route): the server's answer to the hello
onlineEvent(function()
  return ac.OnlineEvent({
    ac.StructItem.key('ACG_NaviKey'),
    key = ac.StructItem.string(32),
  }, function(sender, msg)
    if sender ~= nil then return end
    local car = ac.getCar and ac.getCar(0)
    Net.headers['X-Car-Id'] = car and car.sessionID or 0
    Net.headers['X-Api-Key'] = tostring(msg.key or '')
    Net.hasKey = Net.headers['X-Api-Key'] ~= ''
  end)
end)

Tele.events.request = onlineEvent(function()
  return ac.OnlineEvent({
    ac.StructItem.key('ACG_NaviTeleport'),
    position = ac.StructItem.vec3(),
    landmark = ac.StructItem.uint16(),
    slot = ac.StructItem.byte(),
    flags = ac.StructItem.byte(),
  }, function() end)
end)

onlineEvent(function()
  return ac.OnlineEvent({
    ac.StructItem.key('ACG_NaviTeleportResult'),
    position = ac.StructItem.vec3(),
    direction = ac.StructItem.vec3(),
    heading = ac.StructItem.float(),
    wait = ac.StructItem.uint16(),
    landmark = ac.StructItem.uint16(),
    result = ac.StructItem.byte(),
    slot = ac.StructItem.byte(),
    flags = ac.StructItem.byte(),
  }, function(sender, msg)
    if sender ~= nil then return end
    local ok, err = pcall(Tele.onResult, msg)
    if not ok then logOnce('teleport-result', err) end
  end)
end)

onlineEvent(function()
  return ac.OnlineEvent({
    ac.StructItem.key('ACG_NaviGhost'),
    car = ac.StructItem.byte(),
    seconds = ac.StructItem.byte(),
  }, function(sender, msg)
    if sender ~= nil then return end
    pcall(Tele.onGhost, tonumber(msg.car) or 255, tonumber(msg.seconds) or 0)
  end)
end)

-- Script -----------------------------------------------------------------------------------------------------------------

local required = { ui.drawRectFilled, ui.drawRect, ui.drawLine, ui.dwriteDrawText, ui.dwriteDrawTextClipped, ui.measureDWriteText,
  ui.pushDWriteFont, ui.popDWriteFont, ui.pathLineTo, ui.pathStroke, ac.getUI, ac.getSim }
local supported = true
for i = 1, 12 do
  if required[i] == nil then supported = false end
end

local function step(dt)
  -- Hello until the server answers with the key (it only does to scripts that said hello)
  if not Net.hasKey and helloTries < 6 and now - helloSent > 4 then sayHello(1) end
  if togglePressed() then Win.setOpen(not Win.open) end
  Info.update()
  Map.readCar()
  -- The map is asked for when the window is first opened: a player who never opens it never loads it
  if Win.opened then Graph.update() end
  Voice.update()
  Route.update()
  if now - Guide.lastTick >= 0.1 then
    Guide.lastTick = now
    Guide.tick()
  end
  Voice.tick()
  Radio.tick(dt)
  Tele.tick()
end

function script.update(dt)
  dt = dt or 0
  now = now + dt
  if not supported or broken then return end
  local ok, err = pcall(step, dt)
  if not ok then logOnce('update:' .. tostring(err), err) end
end

-- Can't draw here: the navi goes away quietly (one line in the log), the sounds stop, the server is told
local function giveUp(err)
  broken = true
  logOnce('broken', 'switched off, it can not draw here: ' .. tostring(err))
  sayHello(0)
  if Menu.remove then pcall(Menu.remove) end
  pcall(Voice.clear)
  pcall(Chime.release)
  pcall(Radio.stop)
end

function script.drawUI()
  if not supported or broken then return end
  local ok, err = pcall(Win.draw)
  if ok then
    failedFrames = 0
    return
  end
  -- What the failed frame left open
  while Win.clipDepth > 0 do
    if not pcall(Win.popClip) then Win.clipDepth = 0 end
  end
  while D.fontDepth > 0 do
    pcall(ui.popDWriteFont)
    D.fontDepth = D.fontDepth - 1
  end
  Win.clipTop, Win.clipBottom = nil, nil
  failedFrames = failedFrames + 1
  if failedFrames >= 5 then giveUp(err) end
end

if supported then
  sayHello(1)
  Menu.register()
end

-- For the tests outside the game: the script's parts, when the test harness asks for them before loading it
local hook = rawget(_G, '__ACG_NAVI_TEST')
if type(hook) == 'table' then
  hook.S, hook.cfg, hook.opts, hook.setOption, hook.Stations, hook.Net, hook.Info, hook.Graph, hook.Geo, hook.Map, hook.Roads, hook.Canvas = S, cfg, opts, setOption,
    Stations, Net, Info, Graph, Geo, Map, Roads, Canvas
  hook.Voice, hook.Radio, hook.Tele, hook.Route, hook.Guide, hook.Win, hook.Diag, hook.Menu, hook.clipsText = Voice, Radio, Tele, Route, Guide, Win, Diag, Menu, clipsText
  hook.Chime = Chime
  hook.state = function() return { now = now, broken = broken, supported = supported, helloTries = helloTries } end
end
