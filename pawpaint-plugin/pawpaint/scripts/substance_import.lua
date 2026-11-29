-- substance_import.lua
-- PawPaint plugin: import Adobe Substance 3D Painter work into PawPaint.
--
-- PawPaint's Lua sandbox has no `io` library, so a script cannot open a binary
-- .spp project file itself. This plugin imports the two things Substance
-- Painter can give you instead:
--
--   1. A bundle folder written by the companion Substance Painter plugin
--      (substance_painter/plugins/pawpaint_bridge.py). It contains a
--      substance_export.json index and one PawPaint layer bundle per texture
--      set. Layer names, folders, visibility, opacity, blend modes and
--      per-channel overrides are kept.
--   2. A folder of ordinary Substance Painter texture exports, such as
--      Robot_Body_BaseColor.png, Robot_Body_Roughness.png and so on. Each
--      material gets one paint layer that holds the flattened result.
--
-- Install: copy this file into PawPaint's `scripts` folder and add this line to
-- scripts/autoload.lua (use the full path on your machine):
--     dofile("C:/Program Files (x86)/Steam/steamapps/common/PawPaint/scripts/substance_import.lua")
--
-- Console use (after the file has run once):
--     SubstanceImport.import("C:/exports/robot_pawpaint")
--     SubstanceImport.import("C:/exports/robot_textures", { prefix = "Robot", material = 0 })

local SI = {}
SubstanceImport = SI -- the only global this plugin sets

SI.VERSION = "1.0.0"
SI.PANEL = "Substance Import"

---------------------------------------------------------------------------
-- Small helpers
---------------------------------------------------------------------------

local LAYER_BLENDS = {
  normal = "Normal", multiply = "Multiply", add = "Add", lineardodge = "Add",
  screen = "Screen", overlay = "Overlay", softlight = "Soft Light",
  hardlight = "Hard Light",
}
local MASK_BLENDS = {
  multiply = "Multiply", add = "Add", subtract = "Subtract", min = "Min",
  max = "Max", screen = "Screen", replace = "Replace",
}
local BUILTIN_KINDS = {
  albedo = "color", roughness = "scalar", metallic = "scalar",
  normal = "vector", height = "signed", emission = "color",
}
local MAX_LAYERS, MAX_MASKS, MAX_DEPTH, MAX_NAME = 2000, 16, 10, 256

local function isNull(v)
  return v == nil or (pp and pp.json and v == pp.json.null)
end

local function trim(s)
  return (s:gsub("^%s+", ""):gsub("%s+$", ""))
end

local function sortedKeys(t)
  local keys = {}
  for k in pairs(t) do keys[#keys + 1] = k end
  table.sort(keys, function(a, b) return tostring(a) < tostring(b) end)
  return keys
end

local function squash(s)
  -- "Soft_Light" / "soft light" / "SoftLight" -> "softlight"
  return (tostring(s):lower():gsub("[%s_%-]", ""))
end

function SI.normPath(p)
  if type(p) ~= "string" then return "" end
  p = trim(p)
  p = p:gsub('^"(.*)"$', "%1"):gsub("^'(.*)'$", "%1")
  p = p:gsub("\\", "/")
  if #p > 1 and not p:match("^%a:/$") then p = p:gsub("/+$", "") end
  return p
end

local function isAbsolute(p)
  return p:match("^%a:/") ~= nil or p:sub(1, 1) == "/"
end

function SI.join(dir, rel)
  rel = SI.normPath(rel)
  if rel == "" then return dir end
  if isAbsolute(rel) then return rel end
  rel = rel:gsub("^%./", "")
  if dir:sub(-1) == "/" then return dir .. rel end
  return dir .. "/" .. rel
end

-- There is no io library, so test for a file by asking Lua's loadfile to
-- compile it. The file is never run. A missing file fails with
-- "cannot open"; an image fails with a syntax error, which proves it exists.
function SI.fileExists(path)
  local fn, err = loadfile(path)
  if fn then return true end
  err = tostring(err)
  if err:find("cannot open", 1, true) or err:find("No such file", 1, true) then
    return false
  end
  return true
end

-- Names are limited to MAX_NAME bytes. Cut at a character boundary so a
-- multi-byte UTF-8 character is never split in half.
local function truncName(name)
  name = tostring(name)
  if #name <= MAX_NAME then return name end
  local cut = MAX_NAME
  while cut > 0 do
    local b = name:byte(cut + 1) -- first byte left out
    if b < 0x80 or b >= 0xC0 then break end -- not a continuation byte
    cut = cut - 1
  end
  return name:sub(1, cut)
end

local function clamp01(v)
  if type(v) ~= "number" or v ~= v then return nil end
  if v < 0 then return 0 elseif v > 1 then return 1 end
  return v
end

local function log(msg) pp.log("[Substance Import] " .. tostring(msg)) end

---------------------------------------------------------------------------
-- Channels and materials
---------------------------------------------------------------------------

local function projectChannels()
  local kinds = {}
  for _, c in ipairs(pp.channels.list() or {}) do kinds[c.id] = c.kind end
  for id, kind in pairs(BUILTIN_KINDS) do kinds[id] = kinds[id] or kind end
  return kinds
end

-- Adds the custom channels a bundle lists. Only channels the project doesn't
-- have yet are added. Adding a channel can't be undone in PawPaint.
local function ensureChannels(list, warnings)
  if type(list) ~= "table" then return end
  local have = projectChannels()
  for _, c in ipairs(list) do
    if type(c) == "table" and type(c.id) == "string" and not have[c.id] then
      local kind = (not isNull(c.kind)) and tostring(c.kind):lower() or "color"
      local name = (not isNull(c.name)) and tostring(c.name) or c.id
      if pp.channels.add(c.id, name, kind) then
        log("added custom channel '" .. c.id .. "' (" .. kind .. ")")
        have[c.id] = kind
      else
        warnings[#warnings + 1] = "could not add channel '" .. c.id .. "'"
      end
    end
  end
end

local function materialCount()
  local n = pp.layers.materialCount()
  if (not n or n < 1) and pp.mesh.isLoaded() then n = pp.mesh.materialCount() end
  return n or 0
end

function SI.materialNames()
  local names = {}
  for i = 0, materialCount() - 1 do
    names[#names + 1] = pp.mesh.materialName(i) or ("Material " .. i)
  end
  return names
end

-- Finds the material whose name matches a Substance texture set name: the
-- same name (ignoring case, then punctuation), or else the one material the
-- name ends with after a separator, as in "Robot_Body" for material "Body".
function SI.findMaterial(name)
  if type(name) ~= "string" or name == "" then return nil end
  local names = SI.materialNames()
  local want, wantSq = name:lower(), squash(name):gsub("[^%w]", "")
  for i, n in ipairs(names) do
    if n:lower() == want then return i - 1 end
  end
  for i, n in ipairs(names) do
    if (squash(n):gsub("[^%w]", "")) == wantSq then return i - 1 end
  end
  local best, bestLen, tie = nil, 0, false
  for i, n in ipairs(names) do
    local low = n:lower()
    if #low > 0 and #low < #want and want:sub(-#low) == low then
      local sep = want:sub(-#low - 1, -#low - 1)
      if sep == "_" or sep == " " or sep == "-" or sep == "." then
        if #low > bestLen then best, bestLen, tie = i - 1, #low, false
        elseif #low == bestLen then tie = true end
      end
    end
  end
  if best and not tie then return best end
  return nil
end

local function tileSet(material)
  local set = {}
  local tiles = pp.mesh.udimTiles(material)
  for _, t in ipairs(tiles or { 1001 }) do set[t] = true end
  return set, tiles or { 1001 }
end

---------------------------------------------------------------------------
-- Manifest -> pp.import spec
---------------------------------------------------------------------------

local function layerBlend(mode, warnings, label)
  if isNull(mode) then return nil end
  local m = LAYER_BLENDS[squash(mode)]
  if not m then
    warnings[#warnings + 1] = label .. ": blend mode '" .. tostring(mode) ..
      "' has no PawPaint match, using Normal"
    return "Normal"
  end
  return m
end

local function channelBlend(kind, mode, warnings, label)
  local sq = squash(mode)
  if kind == "signed" then
    if sq == "add" or sq == "lineardodge" then return "Add" end
    if sq == "replace" or sq == "normal" then return "Replace" end
  elseif kind == "vector" then
    return "Normal"
  else
    local m = LAYER_BLENDS[sq]
    if m then return m end
  end
  warnings[#warnings + 1] = label .. ": channel blend '" .. tostring(mode) ..
    "' isn't allowed for a " .. tostring(kind) .. " channel, ignored"
  return nil
end

local function resolveMaps(maps, baseDir, kinds, warnings, label)
  local out, n = {}, 0
  if type(maps) ~= "table" then return out, 0 end
  for _, ch in ipairs(sortedKeys(maps)) do
    local rel = maps[ch]
    if not isNull(rel) then
      if not kinds[ch] then
        warnings[#warnings + 1] = label .. ": unknown channel '" .. tostring(ch) .. "' skipped"
      else
        local path = SI.join(baseDir, tostring(rel))
        if SI.fileExists(path) then
          out[ch] = path
          n = n + 1
        else
          warnings[#warnings + 1] = label .. ": missing file " .. path
        end
      end
    end
  end
  return out, n
end

-- Turns one bundle manifest into a spec pp.import.layers accepts. Anything
-- that would make PawPaint refuse the whole spec (missing files, unknown
-- channels or blend modes, too-deep folders) is fixed or dropped here, with a
-- warning, so one bad map doesn't block the whole import.
function SI.specFromManifest(m, baseDir, material, opts, warnings)
  opts = opts or {}
  if type(m) ~= "table" then return nil, "manifest is not a JSON object" end
  if m.format ~= "pawpaint-layer-bundle" then
    return nil, "manifest format is '" .. tostring(m.format) .. "', expected pawpaint-layer-bundle"
  end
  if m.version ~= 1 then return nil, "unsupported bundle version " .. tostring(m.version) end
  if type(m.layers) ~= "table" or #m.layers == 0 then return nil, "the bundle has no layers" end

  ensureChannels(m.channels, warnings)
  local kinds = projectChannels()
  local allowedTiles = tileSet(material)

  local spec, newIndex, parentOf = {}, {}, {}
  local optional = {} -- spec index -> true: may be left out when video memory is short
  local function depthOf(i) -- folder nesting depth of spec entry i (1 = top level)
    local d, p = 1, parentOf[i]
    while p do d = d + 1; p = parentOf[p] end
    return d
  end

  local wrapper = nil
  if opts.wrapName then
    spec[1] = { type = "Folder", name = truncName(opts.wrapName) }
    wrapper = 1
  end

  for oldIdx, src in ipairs(m.layers) do
    local label = "layer " .. oldIdx .. " (" .. tostring(src.name) .. ")"
    local ltype = type(src.type) == "string" and src.type:sub(1, 1):upper() .. src.type:sub(2):lower() or ""
    if ltype ~= "Fill" and ltype ~= "Paint" and ltype ~= "Folder" then
      warnings[#warnings + 1] = label .. ": unknown type '" .. tostring(src.type) .. "', skipped"
      goto continue
    end

    do
      local L = { type = ltype }
      if not isNull(src.name) then L.name = truncName(src.name) end
      if src.visible == false then L.visible = false end
      if not isNull(src.opacity) then L.opacity = clamp01(src.opacity) end
      L.blendMode = layerBlend(src.blendMode, warnings, label)

      if ltype ~= "Folder" then
        local maps, n = resolveMaps(src.channels, baseDir, kinds, warnings, label)
        L.channels = maps

        if ltype == "Paint" and type(src.tiles) == "table" then
          local tiles = {}
          for _, key in ipairs(sortedKeys(src.tiles)) do
            local tnum = tonumber(key)
            if tnum and allowedTiles[tnum] and tnum ~= 1001 then
              local tmaps, tn = resolveMaps(src.tiles[key], baseDir, kinds, warnings, label .. " tile " .. key)
              if tn > 0 then tiles[tostring(tnum)] = tmaps; n = n + tn end
            elseif tnum ~= 1001 then
              warnings[#warnings + 1] = label .. ": tile " .. tostring(key) ..
                " isn't used by this material, skipped"
            end
          end
          if next(tiles) then L.tiles = tiles end
        end

        if type(src.channelOverrides) == "table" then
          local ov = {}
          for _, ch in ipairs(sortedKeys(src.channelOverrides)) do
            local o = src.channelOverrides[ch]
            if kinds[ch] and type(o) == "table" then
              local e = {}
              if not isNull(o.blendMode) then
                e.blendMode = channelBlend(kinds[ch], o.blendMode, warnings, label)
              end
              if not isNull(o.opacity) then e.opacity = clamp01(o.opacity) end
              if next(e) then ov[ch] = e end
            end
          end
          L.channelOverrides = ov -- {} on purpose: keeps "{}" semantics
        end

        local nc = isNull(src.normalConvention) and nil or tostring(src.normalConvention):lower()
        if nc == "opengl" or nc == "directx" then L.normalConvention = nc end

        if type(src.masks) == "table" then
          local masks = {}
          for mi, mk in ipairs(src.masks) do
            if type(mk) == "table" and not isNull(mk.path) then
              local path = SI.join(baseDir, tostring(mk.path))
              if #masks >= MAX_MASKS then
                warnings[#warnings + 1] = label .. ": more than " .. MAX_MASKS .. " masks, extra ones skipped"
                break
              elseif SI.fileExists(path) then
                local e = { path = path }
                if not isNull(mk.name) then e.name = truncName(mk.name) end
                if not isNull(mk.blendMode) then
                  e.blendMode = MASK_BLENDS[squash(mk.blendMode)]
                  if not e.blendMode then
                    warnings[#warnings + 1] = label .. ": mask " .. mi .. " blend '" ..
                      tostring(mk.blendMode) .. "' unknown, using Max"
                  end
                end
                if mk.enabled == false then e.enabled = false end
                if mk.invert == true then e.invert = true end
                masks[#masks + 1] = e
              else
                warnings[#warnings + 1] = label .. ": missing mask " .. path
              end
            end
          end
          if #masks > 0 then L.masks = masks end
        end

        if n == 0 and not L.masks then
          warnings[#warnings + 1] = label .. ": no usable maps, skipped"
          goto continue
        end
      end

      -- Parent: must be an earlier folder that survived.
      local p = nil
      if not isNull(src.parent) then
        p = newIndex[tonumber(src.parent)]
        if not p or spec[p].type ~= "Folder" then
          warnings[#warnings + 1] = label .. ": parent isn't an earlier folder, put at top level"
          p = nil
        end
      end
      p = p or wrapper
      -- Keep folders within PawPaint's 10-level limit.
      local wanted = p
      while p and ltype == "Folder" and depthOf(p) + 1 > MAX_DEPTH do p = parentOf[p] end
      while p and depthOf(p) > MAX_DEPTH do p = parentOf[p] end
      if p ~= wanted then
        warnings[#warnings + 1] = label .. ": folders nested deeper than " .. MAX_DEPTH ..
          " levels, moved up"
      end

      spec[#spec + 1] = L
      local idx = #spec
      parentOf[idx] = p
      L.parent = p
      newIndex[oldIdx] = idx
      if ltype ~= "Folder" and type(src.substance) == "table" and src.substance.role == "painterResult" then
        optional[idx] = true
      end
    end
    ::continue::
  end

  if #spec == 0 or (wrapper and #spec == 1) then return nil, "nothing left to import" end
  if #spec > MAX_LAYERS then
    return nil, "the bundle has " .. #spec .. " layers, PawPaint imports at most " .. MAX_LAYERS
  end
  return spec, nil, optional
end

-- spec without its optional layers (parents renumbered), and their names.
function SI.withoutOptional(spec, optional)
  local out, newIndex, dropped = {}, {}, {}
  for i, L in ipairs(spec) do
    if optional[i] then
      dropped[#dropped + 1] = tostring(L.name or ("layer " .. i))
    else
      local c = {}
      for k, v in pairs(L) do c[k] = v end
      if c.parent then c.parent = newIndex[c.parent] end
      out[#out + 1] = c
      newIndex[i] = #out
    end
  end
  return out, dropped
end

-- When PawPaint says a job won't fit in video memory, leave out its optional
-- layers (Painter's exact result, a hidden reference) rather than lose it all.
local function fitSpec(job)
  if not (job.optional and next(job.optional) and pp.import.estimate) then return job.spec end
  local e = pp.import.estimate(job.material, job.spec)
  if not e or e.fits ~= false then return job.spec end
  local slim, dropped = SI.withoutOptional(job.spec, job.optional)
  log(string.format("%s: needs about %d MB of video memory and about %d MB is free; leaving out %s to make room",
    job.label, math.floor((e.bytesNeeded or 0) / 1048576 + 0.5), math.floor((e.bytesFree or 0) / 1048576 + 0.5),
    table.concat(dropped, ", ")))
  return slim
end

---------------------------------------------------------------------------
-- Plain Substance texture exports -> one paint layer per material
---------------------------------------------------------------------------

-- Suffixes used by Substance Painter's built-in export presets.
SI.SUFFIXES = {
  { ch = "albedo",    names = { "BaseColor", "Base_Color", "basecolor", "Albedo", "Diffuse", "Color" } },
  { ch = "roughness", names = { "Roughness", "roughness" } },
  { ch = "metallic",  names = { "Metallic", "Metalness", "metallic" } },
  { ch = "normal",    names = { "Normal_OpenGL", "Normal_DirectX", "Normal", "normal" } },
  { ch = "height",    names = { "Height", "height", "Displacement" } },
  { ch = "emission",  names = { "Emissive", "Emission", "emissive" } },
}
SI.PACKED = { "OcclusionRoughnessMetallic", "MetallicSmoothness", "MaskMap", "ORM", "RMA" }
SI.EXTS = { "png", "tga", "jpg", "jpeg", "bmp" }

local function probe(folder, bases, suffix, tile)
  local tileStr = tile and ("." .. tile) or ""
  for _, b in ipairs(bases) do
    for _, ext in ipairs(SI.EXTS) do
      local path = folder .. "/" .. b .. "_" .. suffix .. tileStr .. "." .. ext
      if SI.fileExists(path) then return path end
      if tile then -- some presets write name_1001_BaseColor
        path = folder .. "/" .. b .. "_" .. tile .. "_" .. suffix .. "." .. ext
        if SI.fileExists(path) then return path end
      end
    end
  end
  return nil
end

function SI.layerFromTextures(folder, material, opts, warnings)
  opts = opts or {}
  local matName = pp.mesh.materialName(material) or ("Material " .. material)
  local bases = {}
  local prefix = opts.prefix and trim(opts.prefix) or ""
  if prefix ~= "" then
    bases[#bases + 1] = prefix .. "_" .. matName
    bases[#bases + 1] = prefix
  end
  bases[#bases + 1] = matName
  if opts.textureSet and opts.textureSet ~= matName then
    table.insert(bases, 1, (prefix ~= "" and (prefix .. "_") or "") .. opts.textureSet)
  end

  local _, tiles = tileSet(material)
  local multi = pp.mesh.isMultiTile() and #tiles > 1
  local layer = { type = "Paint", name = truncName("Substance - " .. matName), channels = {} }
  local found, convention = 0, opts.normalConvention or "opengl"

  for _, s in ipairs(SI.SUFFIXES) do
    for _, suffix in ipairs(s.names) do
      local first = multi and tiles[1] or nil
      local path = probe(folder, bases, suffix, first)
      if not path and multi then path = probe(folder, bases, suffix, nil) end
      if path then
        layer.channels[s.ch] = path
        found = found + 1
        if s.ch == "normal" then
          if suffix == "Normal_DirectX" then convention = "directx"
          elseif suffix == "Normal_OpenGL" then convention = "opengl" end
        end
        if multi then
          for ti = 2, #tiles do
            local tp = probe(folder, bases, suffix, tiles[ti])
            if tp then
              layer.tiles = layer.tiles or {}
              layer.tiles[tostring(tiles[ti])] = layer.tiles[tostring(tiles[ti])] or {}
              layer.tiles[tostring(tiles[ti])][s.ch] = tp
            end
          end
        end
        break
      end
    end
  end

  for _, packed in ipairs(SI.PACKED) do
    if probe(folder, bases, packed, multi and tiles[1] or nil) then
      warnings[#warnings + 1] = matName .. ": found a packed '" .. packed ..
        "' map. PawPaint can't split packed maps, so export with the " ..
        "'PBR Metallic Roughness' preset or use the PawPaint Bridge plugin instead"
    end
  end

  if found == 0 then return nil end
  if layer.channels.normal then layer.normalConvention = convention end
  -- These maps are already the flattened stack, so roughness/metallic should
  -- simply replace what's below; Normal blending does that.
  layer.channelOverrides = {}
  return layer, found
end

---------------------------------------------------------------------------
-- Running imports (one material at a time)
---------------------------------------------------------------------------

SI.state = {
  folder = "", prefix = "", material = 1, normal = 1, wrap = true,
  status = "Idle.", busy = false, jobId = nil,
}

local function setStatus(s)
  SI.state.status = s
  log(s)
  if SI._panelBuilt then SI.showPanel() end
end

local function runQueue(jobs, onAll)
  local i, added, failed = 0, 0, 0
  local function nextJob()
    i = i + 1
    local job = jobs[i]
    if not job then
      SI.state.busy, SI.state.jobId = false, nil
      setStatus(string.format("Done: %d layer(s) added%s.", added,
        failed > 0 and (", " .. failed .. " job(s) failed") or ""))
      if onAll then onAll(added, failed) end
      return
    end
    setStatus(string.format("Importing %s into material %d (%d/%d)...",
      job.label, job.material, i, #jobs))
    local id, why = pp.import.layers(job.material, fitSpec(job), function(r)
      added = added + (r.layersAdded or 0)
      if not r.ok then
        failed = failed + 1
        log(job.label .. ": import ended as '" .. tostring(r.state) .. "'")
      end
      for _, lo in ipairs(r.leftOut or {}) do
        log(job.label .. ": left out " .. tostring(lo.path) .. " (" .. tostring(lo.why) .. ")")
      end
      if r.state == "canceled" or r.state == "dropped" then
        SI.state.busy, SI.state.jobId = false, nil
        setStatus("Import " .. r.state .. " (" .. added .. " layer(s) kept).")
        return
      end
      nextJob()
    end)
    if not id then
      failed = failed + 1
      log(job.label .. ": PawPaint refused the import: " .. tostring(why))
      nextJob()
    else
      SI.state.jobId = id
    end
  end
  SI.state.busy = true
  nextJob()
end

local function flushWarnings(warnings)
  for _, w in ipairs(warnings) do log("warning: " .. w) end
  return #warnings
end

-- Main entry point. folder is a bridge export, a single bundle, or a folder
-- of plain texture exports. opts: material (0-based, or nil for automatic),
-- prefix, normalConvention ("opengl"/"directx"), wrap (true/false).
function SI.import(folder, opts)
  opts = opts or {}
  if SI.state.busy then return nil, "an import is already running" end
  if not pp.mesh.isLoaded() then
    setStatus("Open a model or project first.")
    return nil, "no model loaded"
  end
  folder = SI.normPath(folder)
  if folder == "" then setStatus("Enter a folder first."); return nil, "no folder" end
  pp.setTimeLimit(120) -- file probing on big folders can take a moment

  local nMat = materialCount()
  local explicit = opts.material
  if explicit and (explicit < 0 or explicit >= nMat) then
    setStatus("Material " .. explicit .. " doesn't exist.")
    return nil, "bad material"
  end
  local wrap = opts.wrap ~= false
  local warnings, jobs = {}, {}

  local indexPath = folder .. "/substance_export.json"
  local bundlePath = folder .. "/manifest.json"

  if SI.fileExists(indexPath) then
    local index, why = pp.json.readFile(indexPath)
    if not index then setStatus("Can't read substance_export.json: " .. tostring(why)); return nil, why end
    if index.format ~= "pawpaint-substance-export" then
      setStatus("substance_export.json has an unknown format.")
      return nil, "bad index"
    end
    local sets = type(index.textureSets) == "table" and index.textureSets or {}
    for _, ts in ipairs(sets) do
      local mat = explicit or SI.findMaterial(ts.name)
      if mat == nil and type(ts.textureSet) == "string" then
        mat = SI.findMaterial(ts.textureSet) -- Painter's own texture set name
      end
      if mat == nil and nMat == 1 then mat = 0 end
      if mat == nil then
        warnings[#warnings + 1] = "texture set '" .. tostring(ts.name) ..
          "' matches no material (" .. table.concat(SI.materialNames(), ", ") ..
          "). Pick a target material to import it."
      else
        local dir = SI.join(folder, tostring(ts.bundle or ts.name))
        local m, rwhy = pp.json.readFile(dir .. "/manifest.json")
        if not m then
          warnings[#warnings + 1] = tostring(ts.name) .. ": " .. tostring(rwhy)
        else
          local wrapName = (wrap or (explicit and #sets > 1)) and
            ("Substance - " .. tostring(index.source or ts.name) .. " / " .. tostring(ts.name)) or nil
          local spec, swhy, optional = SI.specFromManifest(m, dir, mat, { wrapName = wrapName }, warnings)
          if spec then
            jobs[#jobs + 1] = { material = mat, spec = spec, optional = optional, label = tostring(ts.name) }
          else
            warnings[#warnings + 1] = tostring(ts.name) .. ": " .. tostring(swhy)
          end
        end
      end
    end
  elseif SI.fileExists(bundlePath) then
    local m, why = pp.json.readFile(bundlePath)
    if not m then setStatus("Can't read manifest.json: " .. tostring(why)); return nil, why end
    local tsName = type(m.substance) == "table" and m.substance.textureSet or folder:match("([^/]+)$")
    local mat = explicit or SI.findMaterial(tsName) or pp.layers.activeMaterial()
    local spec, swhy, optional = SI.specFromManifest(m, folder, mat,
      { wrapName = wrap and ("Substance - " .. tostring(tsName)) or nil }, warnings)
    if spec then
      jobs[1] = { material = mat, spec = spec, optional = optional, label = tostring(tsName) }
    else
      warnings[#warnings + 1] = tostring(swhy)
    end
  else
    -- Plain texture exports.
    local mats = {}
    if explicit then mats[1] = explicit else for i = 0, nMat - 1 do mats[#mats + 1] = i end end
    for _, mat in ipairs(mats) do
      local layer, n = SI.layerFromTextures(folder, mat, {
        prefix = opts.prefix, textureSet = opts.textureSet,
        normalConvention = opts.normalConvention,
      }, warnings)
      if layer then
        jobs[#jobs + 1] = { material = mat, spec = { layer }, label = layer.name }
        log(layer.name .. ": found " .. n .. " map(s)")
      end
    end
    if #jobs == 0 then
      warnings[#warnings + 1] = "no Substance textures found in " .. folder ..
        ". Expected names like <prefix>_<Material>_BaseColor.png " ..
        "(materials: " .. table.concat(SI.materialNames(), ", ") .. ")"
    end
  end

  local nw = flushWarnings(warnings)
  if #jobs == 0 then
    setStatus("Nothing to import" .. (nw > 0 and " (see console)." or "."))
    return nil, "nothing to import"
  end
  runQueue(jobs, opts.onDone)
  return #jobs
end

function SI.cancel()
  if SI.state.jobId and pp.import.cancel(SI.state.jobId) then
    setStatus("Canceling...")
    return true
  end
  return false
end

---------------------------------------------------------------------------
-- UI
---------------------------------------------------------------------------

function SI.showPanel()
  local st = SI.state
  local matOptions = { "Auto (match texture set names)" }
  for i, n in ipairs(SI.materialNames()) do matOptions[#matOptions + 1] = (i - 1) .. ": " .. n end
  if st.material > #matOptions then st.material = 1 end

  SI._panelBuilt = true
  pp.ui.panel(SI.PANEL, {
    { type = "text", text = "Import Substance 3D Painter exports  (v" .. SI.VERSION .. ")" },
    { type = "separator" },
    { type = "text", text = "Folder: a PawPaint Bridge export, or plain texture exports." },
    { type = "inputText", label = "Folder (press Enter)", value = st.folder,
      onChange = function(t) st.folder = SI.normPath(t) end },
    { type = "inputText", label = "File prefix (optional, Enter)", value = st.prefix,
      onChange = function(t) st.prefix = trim(t) end },
    { type = "combo", label = "Target material", options = matOptions, value = st.material,
      onChange = function(i) st.material = i end },
    { type = "combo", label = "Plain normal maps", options = { "OpenGL", "DirectX" }, value = st.normal,
      onChange = function(i) st.normal = i end },
    { type = "checkbox", label = "Put each import in a folder", value = st.wrap,
      onChange = function(on) st.wrap = on end },
    { type = "separator" },
    { type = "button", label = "Import", onClick = function()
        SI.import(st.folder, {
          material = st.material > 1 and (st.material - 2) or nil,
          prefix = st.prefix,
          normalConvention = st.normal == 2 and "directx" or "opengl",
          wrap = st.wrap,
        })
      end },
    { type = "button", label = "Cancel import", onClick = function() SI.cancel() end },
    { type = "button", label = "Refresh material list", onClick = function() SI.showPanel() end },
    { type = "separator" },
    { type = "text", text = "Status: " .. st.status },
  })
end

pp.ui.addCommand("Substance Import...", function() SI.showPanel() end)
log("loaded v" .. SI.VERSION .. ". Use Plugins > Substance Import...")

return SI
