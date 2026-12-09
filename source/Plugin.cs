using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using Biofactory.Environment;
using Biofactory.Simulation;
using Biofactory.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using GameTerrain = Biofactory.Environment.Terrain;

namespace BiofactoryDarkness
{
    /// <summary>
    /// Biofactory: darkness mod.
    /// The whole map is covered by a black overlay; buildings punch soft holes
    /// in it, so the map is only visible around the player's constructions.
    /// </summary>
    [BepInPlugin(PluginGuid, "Sixth Sense", "1.2.0")]
    public class DarknessPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "dsh.biofactory.sixthsense";

        private ConfigEntry<bool> _enabled;
        private ConfigEntry<bool> _debugCommands;
        private ConfigEntry<float> _defaultRadius;
        private ConfigEntry<float> _cursorRadius;
        private ConfigEntry<float> _softness;
        private ConfigEntry<float> _glowIntensity;
        private ConfigEntry<float> _scanInterval;

        private ConfigEntry<bool> _starterFleshPlaza;
        private ConfigEntry<int> _plazaRadius;
        private ConfigEntry<bool> _placeBrain;
        private ConfigEntry<string> _brainItem;
        private ConfigEntry<bool> _fleshTerrainLight;
        private ConfigEntry<float> _fleshTerrainRadius;

        private readonly Dictionary<string, ConfigEntry<float>> _radiusEntries = new Dictionary<string, ConfigEntry<float>>();

        private GameObject _overlayRoot;
        private MeshRenderer _darkRenderer;
        private MeshRenderer _glowRenderer;
        private Texture2D _darkTex;
        private Texture2D _glowTex;
        private Material _darkMat;
        private Material _glowMat;

        private int _w, _h;
        private Vector2 _origin;
        private Vector3 _terrainPos;
        private float _nextScan;
        private float _nextCaveCheck;
        private float _nextRebuild;
        private int _lastSignature;
        private Color32[] _darkPixels;
        private Color32[] _glowPixels;
        private Vector2 _lastCursor = new Vector2(-9999f, -9999f);
        private readonly List<LightCell> _lights = new List<LightCell>();
        private bool _caveWasEnabled = true;
        private bool _caveTouched;
        private bool _configDirty;
        private bool _starterPlazaApplied;
        private bool _plazaRunning;
        private bool _brainPlaced;
        private float _nextStartZoneCheck;
        private float _worldLoadedSince;

        private float _nextCommandCheck;

        private struct LightCell
        {
            public int X;
            public int Y;
            public float Radius;
        }

        private void Awake()
        {
            _enabled = Config.Bind("General", "Enabled", true, "Enable the darkness overlay.");
            _debugCommands = Config.Bind("General", "DebugCommands", false, "Read BepInEx/command.txt debug commands (for testing).");
            _defaultRadius = Config.Bind("General", "DefaultRadius", 2f, "Default light radius in cells for buildings without an explicit override.");
            _cursorRadius = Config.Bind("General", "CursorRadius", 2.5f, "Small light around the mouse cursor, so building is possible in the dark. Set to 0 to disable.");
            _softness = Config.Bind("General", "Softness", 1f, "Width in cells of the soft edge of every light. Set to 0 for hard edges.");
            _glowIntensity = Config.Bind("General", "GlowIntensity", 0.06f, "Extra brightness added inside lit areas (0..1). Set to 0 for plain holes.");
            _scanInterval = Config.Bind("General", "ScanInterval", 0.4f, "How often (seconds) to look for placed/removed buildings.");

            _starterFleshPlaza = Config.Bind("StartZone", "StarterFleshPlaza", true, "Create a round Flesh Tile room at the centre of a new world.");
            _plazaRadius = Config.Bind("StartZone", "PlazaRadius", 20, "Radius of the starting Flesh Tile circle in cells.");
            _placeBrain = Config.Bind("StartZone", "PlaceBrain", true, "Place a brain building in the centre of the starting circle.");
            _brainItem = Config.Bind("StartZone", "BrainItem", "Research Brain", "Item name of the brain placed in the centre.");
            _fleshTerrainLight = Config.Bind("StartZone", "FleshTerrainLight", true, "Flesh terrain cells light themselves (radius from FleshTerrainRadius).");
            _fleshTerrainRadius = Config.Bind("StartZone", "FleshTerrainRadius", 0f, "Light radius of a flesh terrain cell in cells.");

            Config.Save();

            Logger.LogInfo("Sixth Sense loaded. Radii config: " + Config.ConfigFilePath);
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (scene.name != "SampleScene")
            {
                DestroyOverlay();
                return;
            }
            _starterPlazaApplied = false;
            _plazaRunning = false;
            _brainPlaced = false;
            _nextStartZoneCheck = 0f;
            _worldLoadedSince = 0f;
        }

        private void TryApplyStartZone()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null) return;
            var sys = world.GetExistingSystemManaged<SaveAndLoadSystem>();
            if (sys == null) return;
            if (Field(sys, "_loadState")?.ToString() != "WorldLoaded")
            {
                _worldLoadedSince = 0f;
                return;
            }
            if (_worldLoadedSince == 0f) _worldLoadedSince = Time.realtimeSinceStartup;

            if (!_starterPlazaApplied && !_plazaRunning && Time.realtimeSinceStartup - _worldLoadedSince >= 2.5f)
                TryApplyStarterPlaza(sys);
        }

        private void TryApplyStarterPlaza(SaveAndLoadSystem sys)
        {
            if (!_starterFleshPlaza.Value)
            {
                _starterPlazaApplied = true;
                return;
            }
            if (!(Field(sys, "_newGame") is bool b && b))
            {
                _starterPlazaApplied = true;
                return;
            }
            if (_plazaRunning) return;
            StartCoroutine(StarterPlazaRoutine());
        }

        private IEnumerator StarterPlazaRoutine()
        {
            _plazaRunning = true;
            bool applied = false;
            for (int attempt = 0; attempt < 8 && !applied; attempt++)
            {
                if (!Services.TryGet<GameTerrain>(out var terrain) ||
                    !Services.TryGet<TerrainBackground>(out var background) ||
                    !Services.TryGet<DataRegistryManager>(out var drm) || drm.dataRegistry == null)
                {
                    yield return new WaitForSeconds(1f);
                    continue;
                }

                Vector2 min, max;
                bool boundsOk = true;
                try { terrain.GetCameraBounds(out min, out max); }
                catch { boundsOk = false; min = max = Vector2.zero; }
                if (!boundsOk) { yield return new WaitForSeconds(1f); continue; }
                int w = Mathf.RoundToInt(max.x - min.x);
                int h = Mathf.RoundToInt(max.y - min.y + 1f);
                if (w < 200 || h < 100) { yield return new WaitForSeconds(1f); continue; }
                if (terrain.Cells == null || background.Cells == null) { yield return new WaitForSeconds(1f); continue; }

                var tileItem = drm.dataRegistry.items.FirstOrDefault(i => i.name == "Flesh Tile");
                var bgGrid = (MarchingSquaresGrid)Field(background, "_marchingSquaresGrid");
                if (tileItem == null || tileItem.terrainBlock == null || bgGrid == null)
                {
                    yield return new WaitForSeconds(1f);
                    continue;
                }
                int fleshIndex = bgGrid.GetTerrainBlockIndex(tileItem.terrainBlock);
                if (fleshIndex < 0)
                {
                    Logger.LogWarning("Starter plaza: '" + tileItem.terrainBlock.name + "' is not in the background palette.");
                    break;
                }

                int radius = Mathf.Max(4, _plazaRadius.Value);
                int cx = Mathf.RoundToInt((min.x + max.x) * 0.5f);
                int cy = Mathf.RoundToInt((min.y + max.y) * 0.5f);

                // 1) carve a round cave (one row per frame to avoid a long hitch)
                for (int y = -radius; y <= radius; y++)
                {
                    try
                    {
                        for (int x = -radius; x <= radius; x++)
                        {
                            if (x * x + y * y > radius * radius) continue;
                            terrain.SetTerrainID(new Vector2(cx + x, cy + y), 0, 1);
                        }
                    }
                    catch (Exception e) { Logger.LogError("plaza carve row " + y + ": " + e); }
                    yield return null;
                }

                // 2) fill the round cave with Flesh Tile background
                int painted = 0;
                for (int y = -radius; y <= radius; y++)
                {
                    int rowPainted = 0;
                    try
                    {
                        for (int x = -radius; x <= radius; x++)
                        {
                            if (x * x + y * y > radius * radius) continue;
                            background.SetBackground(new Vector2(cx + x, cy + y), tileItem.terrainBlock, 1);
                            rowPainted++;
                        }
                    }
                    catch (Exception e) { Logger.LogError("plaza flesh row " + y + ": " + e); }
                    painted += rowPainted;
                    yield return null;
                }

                applied = painted > 0;
                Logger.LogInfo("Starter Flesh Tile sphere: center=" + cx + "," + cy + " radius=" + radius + " tiles=" + painted);
                if (applied && _placeBrain.Value) PlaceBrain(cx, cy);
                _lastSignature = 0;
                _nextScan = 0f;
                break;
            }
            if (!applied) Logger.LogWarning("Starter plaza could not be created.");
            _plazaRunning = false;
            _starterPlazaApplied = true;
        }

        private void PlaceBrain(int cx, int cy)
        {
            if (_brainPlaced) return;
            if (!Services.TryGet<DataRegistryManager>(out var drm) || drm.dataRegistry == null) return;
            var item = drm.dataRegistry.items.FirstOrDefault(i => i.name == _brainItem.Value)
                       ?? drm.dataRegistry.items.FirstOrDefault(i => i.name == "Hive Mind Brain");
            if (item == null)
            {
                Logger.LogWarning("Brain item not found: " + _brainItem.Value);
                return;
            }
            var mods = ItemToModuleSystem.GetModulesFromItem(item.GetID());
            if (mods == null || mods.Count == 0)
            {
                Logger.LogWarning("Brain has no module prefabs: " + item.name);
                return;
            }
            var em = World.DefaultGameObjectInjectionWorld.EntityManager;
            var e = em.Instantiate(mods[0]);
            var lt = em.GetComponentData<LocalTransform>(e);
            lt.Position = new float3(cx, cy, -1f);
            em.SetComponentData(e, lt);
            if (em.HasComponent<GridOccupant>(e))
            {
                var go = em.GetComponentData<GridOccupant>(e);
                go.isDirty = true;
                em.SetComponentData(e, go);
            }
            PlacementRules.Place(em, e);
            _brainPlaced = true;
            Logger.LogInfo("Brain placed: item='" + item.name + "' at " + cx + "," + cy + " e" + e.Index);
        }

        private void Update()
        {
            if (_debugCommands.Value) CheckCommands();

            if (Input.GetKeyDown(KeyCode.F9))
            {
                _enabled.Value = !_enabled.Value;
                Logger.LogInfo("Darkness " + (_enabled.Value ? "ON" : "OFF"));
                if (!_enabled.Value) DestroyOverlay();
            }
            if (Input.GetKeyDown(KeyCode.F6))
            {
                Config.Reload();
                _radiusEntries.Clear();
                _lastSignature = 0;
                Logger.LogInfo("Config reloaded.");
            }

            if (!_enabled.Value) return;
            if (SceneManager.GetActiveScene().name != "SampleScene")
            {
                if (_overlayRoot != null) DestroyOverlay();
                return;
            }

            if (Time.realtimeSinceStartup >= _nextStartZoneCheck)
            {
                _nextStartZoneCheck = Time.realtimeSinceStartup + 1f;
                TryApplyStartZone();
            }

            if (!EnsureOverlay())
            {
                if (_overlayRoot != null) DestroyOverlay();
                return;
            }

            if (Time.realtimeSinceStartup >= _nextCaveCheck)
            {
                _nextCaveCheck = Time.realtimeSinceStartup + 2f;
                SetCaveDarkening(false);
            }

            if (Time.realtimeSinceStartup >= _nextScan)
            {
                _nextScan = Time.realtimeSinceStartup + Mathf.Max(0.1f, _scanInterval.Value);
                ScanBuildings();
            }

            Vector2 cursor = GetCursorWorld();
            bool cursorMoved = (cursor - _lastCursor).sqrMagnitude > 0.09f;
            int sig = ComputeSignature(cursor);
            bool needsRebuild = sig != _lastSignature || (cursorMoved && _cursorRadius.Value > 0.01f);
            if (needsRebuild && Time.realtimeSinceStartup >= _nextRebuild)
            {
                _nextRebuild = Time.realtimeSinceStartup + 0.05f;
                _lastSignature = sig;
                _lastCursor = cursor;
                RebuildTextures(cursor);
            }
        }

        // ---------------------------------------------------------------- overlay

        private bool EnsureOverlay()
        {
            if (!Services.TryGet<GameTerrain>(out var terrain)) return false;
            var pos = terrain.transform.position;
            Vector2 min, max;
            try { terrain.GetCameraBounds(out min, out max); }
            catch { return false; }
            int w = Mathf.RoundToInt(max.x - min.x);
            int h = Mathf.RoundToInt(max.y - min.y + 1f);
            if (w < 2 || h < 2) return false;

            if (_overlayRoot != null && _w == w && _h == h && _terrainPos == pos)
            {
                return true;
            }

            DestroyOverlay();

            _w = w;
            _h = h;
            _origin = new Vector2(min.x, min.y - 0.5f);
            _terrainPos = pos;

            _darkTex = new Texture2D(w, h, TextureFormat.RGBA32, false, true)
            {
                name = "BiofactoryDarknessMask",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            _glowTex = new Texture2D(w, h, TextureFormat.RGBA32, false, true)
            {
                name = "BiofactoryDarknessGlow",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };

            var shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null)
            {
                Logger.LogError("URP/Unlit shader not found; cannot create darkness overlay.");
                return false;
            }

            _darkMat = CreateTransparentMaterial(shader, _darkTex, "BiofactoryDarknessMat", 3100, additive: false);
            _glowMat = CreateTransparentMaterial(shader, _glowTex, "BiofactoryDarknessGlowMat", 3101, additive: true);

            _overlayRoot = new GameObject("BiofactoryDarknessOverlay");
            _darkPixels = new Color32[w * h];
            _glowPixels = new Color32[w * h];
            var center = new Vector3(_origin.x + w * 0.5f, _origin.y + h * 0.5f, -9f);
            var quad = MakeQuad();

            var darkGo = new GameObject("Darkness");
            darkGo.transform.SetParent(_overlayRoot.transform, false);
            darkGo.transform.position = center;
            darkGo.transform.localScale = new Vector3(w, h, 1f);
            darkGo.AddComponent<MeshFilter>().sharedMesh = quad;
            _darkRenderer = darkGo.AddComponent<MeshRenderer>();
            _darkRenderer.sharedMaterial = _darkMat;
            _darkRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _darkRenderer.receiveShadows = false;

            var glowGo = new GameObject("Glow");
            glowGo.transform.SetParent(_overlayRoot.transform, false);
            glowGo.transform.position = center + new Vector3(0f, 0f, 0.02f);
            glowGo.transform.localScale = new Vector3(w, h, 1f);
            glowGo.AddComponent<MeshFilter>().sharedMesh = quad;
            _glowRenderer = glowGo.AddComponent<MeshRenderer>();
            _glowRenderer.sharedMaterial = _glowMat;
            _glowRenderer.shadowCastingMode = ShadowCastingMode.Off;
            _glowRenderer.receiveShadows = false;

            SetCaveDarkening(false);
            _lastSignature = 0;
            _lights.Clear();
            RebuildTextures(GetCursorWorld());

            Logger.LogInfo("Darkness overlay created: " + w + "x" + h + " at " + center + " (origin " + _origin + ")");
            return true;
        }

        private static Mesh MakeQuad()
        {
            var mesh = new Mesh { name = "BiofactoryDarknessQuad" };
            mesh.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f),
                new Vector3(0.5f, 0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f)
            };
            mesh.uv = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) };
            mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Material CreateTransparentMaterial(Shader shader, Texture2D texture, string name, int queue, bool additive)
        {
            var mat = new Material(shader) { name = name };
            mat.SetFloat("_Surface", 1f);   // transparent
            mat.SetFloat("_Blend", additive ? 2f : 0f);
            mat.SetFloat("_SrcBlend", (float)(additive ? BlendMode.One : BlendMode.SrcAlpha));
            mat.SetFloat("_DstBlend", (float)(additive ? BlendMode.One : BlendMode.OneMinusSrcAlpha));
            mat.SetFloat("_ZWrite", 0f);
            mat.SetFloat("_Cull", 0f);
            mat.SetFloat("_ZTest", (float)CompareFunction.Always);
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.renderQueue = queue;
            mat.SetTexture("_BaseMap", texture);
            mat.SetColor("_BaseColor", Color.white);
            return mat;
        }

        private void DestroyOverlay()
        {
            if (_overlayRoot != null) UnityEngine.Object.Destroy(_overlayRoot);
            _overlayRoot = null;
            _darkRenderer = null;
            _glowRenderer = null;
            if (_darkTex != null) UnityEngine.Object.Destroy(_darkTex);
            if (_glowTex != null) UnityEngine.Object.Destroy(_glowTex);
            if (_darkMat != null) UnityEngine.Object.Destroy(_darkMat);
            if (_glowMat != null) UnityEngine.Object.Destroy(_glowMat);
            _darkTex = null;
            _glowTex = null;
            _darkMat = null;
            _glowMat = null;
            _w = 0;
            _h = 0;
            _darkPixels = null;
            _glowPixels = null;
            _lastSignature = 0;
            if (_caveTouched) SetCaveDarkening(true);
            _caveTouched = false;
        }

        // ---------------------------------------------------------------- lights

        private void ScanBuildings()
        {
            _lights.Clear();
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null) return;
            var em = world.EntityManager;
            var registry = Services.TryGet<DataRegistryManager>(out var drm) ? drm : null;
            Services.TryGet<GameTerrain>(out var terrain);

            EntityQuery query;
            try
            {
                var desc = new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<GridOccupant>(),
                        ComponentType.ReadOnly<LocalTransform>()
                    },
                    Any = new[]
                    {
                        ComponentType.ReadOnly<ModuleComponent>(),
                        ComponentType.ReadOnly<LiquidPipeComponent>(),
                        ComponentType.ReadOnly<ColonComponent>()
                    },
                    None = new[]
                    {
                        ComponentType.ReadOnly<PreviewTag>(),
                        ComponentType.ReadOnly<PendingRemovalTag>(),
                        ComponentType.ReadOnly<DoNotSaveTag>()
                    }
                };
                query = em.CreateEntityQuery(desc);
            }
            catch (Exception e)
            {
                Logger.LogError("query failed: " + e.Message);
                return;
            }

            var map = new Dictionary<long, float>();
            var entities = query.ToEntityArray(Allocator.Temp);
            try
            {
                foreach (var e in entities)
                {
                    var occupant = em.GetComponentData<GridOccupant>(e);
                    var transform = em.GetComponentData<LocalTransform>(e);

                    string itemName;
                    if (em.HasComponent<ModuleComponent>(e))
                    {
                        var module = em.GetComponentData<ModuleComponent>(e);
                        itemName = null;
                        if (registry != null)
                        {
                            var item = registry.GetItem(module.ItemID);
                            if (item != null) itemName = item.name;
                        }
                    }
                    else if (em.HasComponent<LiquidPipeComponent>(e))
                    {
                        itemName = "Liquid Pipe";
                    }
                    else
                    {
                        itemName = "Conveyor Colon";
                    }

                    float radius = GetRadius(itemName, 0);
                    if (radius < 0f) continue;

                    int sx = math.max(1, occupant.moduleSize.x);
                    int sy = math.max(1, occupant.moduleSize.y);
                    for (int i = 0; i < sx; i++)
                    {
                        for (int j = 0; j < sy; j++)
                        {
                            int2 cell;
                            try { cell = GridOccupancySystem.GetFootprintCell(in occupant, in transform, i, j); }
                            catch { cell = default; }
                            if (Mathf.Abs(cell.x) > 100000 || Mathf.Abs(cell.y) > 100000) continue;
                            AddLight(map, cell.x, cell.y, radius);
                        }
                    }
                }
            }
            finally
            {
                entities.Dispose();
                query.Dispose();
            }

            if (terrain != null) AddFleshTerrainLights(terrain, map);

            foreach (var kv in map)
            {
                int x = (int)(kv.Key >> 32);
                int y = (int)(kv.Key & 0xffffffffL);
                _lights.Add(new LightCell { X = x, Y = y, Radius = kv.Value });
            }

            if (_configDirty)
            {
                _configDirty = false;
                Config.Save();
            }
        }

        private static void AddLight(Dictionary<long, float> map, int x, int y, float radius)
        {
            if (radius < 0f) return;
            long key = ((long)x << 32) ^ (uint)y;
            if (map.TryGetValue(key, out var existing))
            {
                if (radius > existing) map[key] = radius;
            }
            else map[key] = radius;
        }

        private void AddFleshTerrainLights(GameTerrain terrain, Dictionary<long, float> map)
        {
            if (!_fleshTerrainLight.Value) return;
            var cam = GameCamera();
            if (cam == null) return;
            Services.TryGet<TerrainBackground>(out var background);
            float halfH = cam.orthographicSize + 14f;
            float halfW = halfH * cam.aspect + 14f;
            var cp = cam.transform.position;
            int minX = Mathf.FloorToInt(cp.x - halfW);
            int maxX = Mathf.CeilToInt(cp.x + halfW);
            int minY = Mathf.FloorToInt(cp.y - halfH);
            int maxY = Mathf.CeilToInt(cp.y + halfH);
            float radius = Mathf.Max(0f, _fleshTerrainRadius.Value);
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    var pos = new Vector2(x + 0.5f, y + 0.5f);
                    var foreground = terrain.GetTerrainBlockAtPosition(pos);
                    if (foreground != null)
                    {
                        if (foreground.name.IndexOf("flesh", StringComparison.OrdinalIgnoreCase) >= 0)
                            AddLight(map, x, y, radius);
                        continue;
                    }
                    if (background == null) continue;
                    var back = background.GetTerrainBlockAtPosition(pos);
                    if (back != null && back.name.IndexOf("flesh", StringComparison.OrdinalIgnoreCase) >= 0)
                        AddLight(map, x, y, radius);
                }
            }
        }

        private float GetRadius(string itemName, int itemId)
        {
            if (string.IsNullOrEmpty(itemName)) return Mathf.Max(0f, _defaultRadius.Value);
            if (_radiusEntries.TryGetValue(itemName, out var entry)) return Mathf.Max(-1f, entry.Value);

            float fallback = DefaultRadiusFor(itemName);
            var e = Config.Bind("Radii", itemName, fallback, "Light radius for '" + itemName + "' in cells (0 = only its own cells, -1 = no light at all).");
            _radiusEntries[itemName] = e;
            _configDirty = true;
            return Mathf.Max(-1f, e.Value);
        }

        private float DefaultRadiusFor(string name)
        {
            string n = name.ToLowerInvariant();
            if (n.Contains("geyser") || n.Contains("resourcenode")) return -1f;
            if (n.Contains("spore light")) return 6f;
            if (n.Contains("energy node")) return 3f;
            if (n.Contains("energy cell")) return 2f;
            if (n.Contains("brain")) return 5f;
            if (n.Contains("reactor") || n.Contains("heart")) return 3f;
            if (n.Contains("flesh")) return 0f;
            if (n.Contains("conveyor") || n.Contains("pipe") || n.Contains("colon")) return 1f;
            return Mathf.Max(0f, _defaultRadius.Value);
        }

        private int ComputeSignature(Vector2 cursor)
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + _w;
                hash = hash * 31 + _h;
                foreach (var l in _lights)
                {
                    hash = hash * 31 + l.X;
                    hash = hash * 31 + l.Y;
                    hash = hash * 31 + Mathf.RoundToInt(l.Radius * 10f);
                }
                if (_cursorRadius.Value > 0.01f)
                {
                    hash = hash * 31 + Mathf.RoundToInt(cursor.x * 4f);
                    hash = hash * 31 + Mathf.RoundToInt(cursor.y * 4f);
                }
                hash = hash * 31 + Mathf.RoundToInt(_glowIntensity.Value * 100f);
                return hash;
            }
        }

        private void RebuildTextures(Vector2 cursor)
        {
            if (_darkTex == null) return;
            int count = _w * _h;
            var dark = _darkPixels;
            var glow = _glowPixels;
            if (dark == null || dark.Length != count) { dark = new Color32[count]; _darkPixels = dark; }
            if (glow == null || glow.Length != count) { glow = new Color32[count]; _glowPixels = glow; }
            var darkBlack = new Color32(0, 0, 0, 255);
            var glowBlack = new Color32(0, 0, 0, 255);
            for (int i = 0; i < count; i++)
            {
                dark[i] = darkBlack;
                glow[i] = glowBlack;
            }

            float soft = Mathf.Max(0.05f, _softness.Value);
            float glowMax = Mathf.Clamp01(_glowIntensity.Value);

            foreach (var light in _lights)
            {
                // light.X/Y are world cell coordinates (integer, cell centre + 0.5)
                float tx = (light.X + 0.5f - _origin.x) - 0.5f;
                float ty = (light.Y + 0.5f - _origin.y) - 0.5f;
                Punch(dark, glow, tx, ty, light.Radius, soft, glowMax, 1f);
            }

            if (_cursorRadius.Value > 0.01f)
            {
                float tx = (cursor.x - _origin.x) - 0.5f;
                float ty = (cursor.y - _origin.y) - 0.5f;
                Punch(dark, glow, tx, ty, _cursorRadius.Value, soft, glowMax, 0.6f);
            }

            _darkTex.SetPixels32(dark);
            _darkTex.Apply(false, false);
            _glowTex.SetPixels32(glow);
            _glowTex.Apply(false, false);
        }

        private void Punch(Color32[] dark, Color32[] glow, float cellX, float cellY, float radius, float soft, float glowMax, float glowScale)
        {
            int r = Mathf.CeilToInt(radius + soft + 1f);
            int minX = Mathf.Max(0, Mathf.FloorToInt(cellX - r));
            int maxX = Mathf.Min(_w - 1, Mathf.CeilToInt(cellX + r));
            int minY = Mathf.Max(0, Mathf.FloorToInt(cellY - r));
            int maxY = Mathf.Min(_h - 1, Mathf.CeilToInt(cellY + r));
            float glowRadius = Mathf.Max(0.001f, radius + soft);
            for (int y = minY; y <= maxY; y++)
            {
                int row = y * _w;
                float dy = (y - cellY);
                for (int x = minX; x <= maxX; x++)
                {
                    float dx = (x - cellX);
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    if (d > radius + soft) continue;
                    float a = Mathf.Clamp01((d - radius) / soft);
                    int idx = row + x;
                    byte aByte = (byte)Mathf.RoundToInt(a * 255f);
                    if (aByte < dark[idx].a) dark[idx] = new Color32(0, 0, 0, aByte);

                    if (glowMax > 0f)
                    {
                        float g = glowMax * Mathf.Clamp01(1f - d / glowRadius) * glowScale;
                        byte gb = (byte)Mathf.RoundToInt(Mathf.Clamp01(g) * 255f);
                        if (gb > glow[idx].r) glow[idx] = new Color32(gb, gb, gb, 255);
                    }
                }
            }
        }

        // ---------------------------------------------------------------- helpers

        private Vector2 GetCursorWorld()
        {
            var cam = GameCamera();
            if (cam == null) return new Vector2(-9999f, -9999f);
            Vector3 screen = InputHandler.MousePosition;
            screen.z = Mathf.Abs(cam.transform.position.z);
            Vector3 world = cam.ScreenToWorldPoint(screen);
            return new Vector2(world.x, world.y);
        }

        private static Camera GameCamera()
        {
            var cams = UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsSortMode.None);
            return cams.FirstOrDefault(c => c.GetComponent("CameraController") != null) ?? Camera.main;
        }

        private ScriptableRendererFeature FindCaveFeature()
        {
            if (!(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset urp)) return null;
            var list = (ScriptableRendererData[])Field(urp, "m_RendererDataList");
            if (list == null) return null;
            foreach (var rd in list)
            {
                if (rd == null) continue;
                var features = (List<ScriptableRendererFeature>)Field(rd, "m_RendererFeatures");
                if (features == null) continue;
                foreach (var f in features)
                    if (f != null && f.GetType().Name == "CaveDarkeningFeature") return f;
            }
            return null;
        }

        private void SetCaveDarkening(bool enabled)
        {
            var f = FindCaveFeature();
            if (f == null) return;
            if (!_caveTouched)
            {
                var current = Field(f, "caveDarkeningEnabled");
                _caveWasEnabled = current is bool b && b;
                _caveTouched = true;
            }
            try { SetField(f, "caveDarkeningEnabled", enabled); }
            catch (Exception e) { Logger.LogWarning("cave toggle failed: " + e.Message); }
        }

        private static object Field(object obj, string name)
        {
            if (obj == null) return null;
            var t = obj.GetType();
            while (t != null)
            {
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (f != null) return f.GetValue(obj);
                t = t.BaseType;
            }
            return null;
        }

        private static void SetField(object obj, string name, object value)
        {
            var t = obj.GetType();
            while (t != null)
            {
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (f != null) { f.SetValue(obj, value); return; }
                t = t.BaseType;
            }
            throw new MissingFieldException(obj.GetType().Name, name);
        }

        // ---------------------------------------------------------------- debug

        private void CheckCommands()
        {
            if (Time.realtimeSinceStartup < _nextCommandCheck) return;
            _nextCommandCheck = Time.realtimeSinceStartup + 0.4f;
            string path = System.IO.Path.Combine(Paths.GameRootPath, "BepInEx", "command.txt");
            if (!System.IO.File.Exists(path)) return;
            string[] lines;
            try
            {
                lines = System.IO.File.ReadAllLines(path);
                System.IO.File.Delete(path);
            }
            catch (Exception e) { Logger.LogError("cmd read failed: " + e.Message); return; }
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                Logger.LogInfo("CMD: " + line);
                try { ExecuteCommand(line); }
                catch (Exception e) { Logger.LogError("CMD failed '" + line + "': " + e); }
            }
        }

        private void ExecuteCommand(string line)
        {
            var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            switch (parts[0].ToLowerInvariant())
            {
                case "capture": StartCoroutine(Capture(parts.Length > 1 ? parts[1] : "cmd")); break;
                case "newgame": StartNewGame(); break;
                case "continue": ContinueGame(); break;
                case "mods": DumpModules(); break;
                case "status": Status(); break;
                case "spawn": SpawnModule(parts); break;
                case "cam": SetCamera(parts); break;
                case "findopen": FindOpen(); break;
                case "radius": SetRadius(parts); break;
                case "rebuild": _lastSignature = 0; break;
                case "reload": Config.Reload(); _radiusEntries.Clear(); _lastSignature = 0; Logger.LogInfo("config reloaded"); break;
                case "plaza": if (!_plazaRunning) { _starterPlazaApplied = false; StartCoroutine(StarterPlazaRoutine()); } break;
                case "itemsru": ItemsRu(); break;
                case "terraintest": TerrainTest(); break;
                case "tt2": TerrainTest2(); break;
                case "closeui": CloseUI(); break;
                case "hideui": SetUIDocuments(false); break;
                case "showui": SetUIDocuments(true); break;
                default: Logger.LogWarning("unknown command: " + line); break;
            }
        }

        private IEnumerator Capture(string tag)
        {
            yield return new WaitForEndOfFrame();
            try
            {
                string dir = System.IO.Path.Combine(Paths.GameRootPath, "BepInEx", "captures");
                System.IO.Directory.CreateDirectory(dir);
                string file = System.IO.Path.Combine(dir, "shot_" + tag + "_" + DateTime.Now.ToString("HHmmss") + ".png");
                ScreenCapture.CaptureScreenshot(file);
                Logger.LogInfo("Captured " + file);
            }
            catch (Exception e) { Logger.LogError("Capture failed: " + e); }
        }

        private void SetRadius(string[] parts)
        {
            if (parts.Length < 3) return;
            var e = Config.Bind("Radii", parts[1], DefaultRadiusFor(parts[1]), "Light radius in cells.");
            e.Value = float.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
            _radiusEntries[parts[1]] = e;
            _lastSignature = 0;
        }

        private void StartNewGame()
        {
            try
            {
                var c = UnityEngine.Object.FindObjectsByType<MainMenuUIController>(FindObjectsSortMode.None).FirstOrDefault();
                if (c == null) { Logger.LogWarning("no MainMenuUIController"); return; }
                var menu = Field(c, "_newGameMenu");
                if (menu != null)
                {
                    var toggle = Field(menu, "_skipToggle");
                    if (toggle != null)
                    {
                        var p = toggle.GetType().GetProperty("value");
                        if (p != null) p.SetValue(toggle, true);
                    }
                }
                c.OpenNewGameMenu();
                Logger.LogInfo("newgame -> " + c.StartNewGame());
            }
            catch (Exception e) { Logger.LogError("newgame failed: " + e); }
        }

        private void ContinueGame()
        {
            try
            {
                var c = UnityEngine.Object.FindObjectsByType<MainMenuUIController>(FindObjectsSortMode.None).FirstOrDefault();
                if (c == null) { Logger.LogWarning("no MainMenuUIController"); return; }
                var m = c.GetType().GetMethod("Continue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (m == null) { Logger.LogWarning("Continue method not found"); return; }
                m.Invoke(c, null);
                Logger.LogInfo("continue invoked");
            }
            catch (Exception e) { Logger.LogError("continue failed: " + e); }
        }

        private void Status()
        {
            var cam = GameCamera();
            Logger.LogInfo("status: overlay=" + (_overlayRoot != null) + " size=" + _w + "x" + _h + " origin=" + _origin
                + " lights=" + _lights.Count + " cursor=" + _lastCursor + " cam=" + (cam ? cam.transform.position.ToString() + " size=" + cam.orthographicSize : "null"));
            int n = 0;
            foreach (var l in _lights)
            {
                if (n++ >= 12) break;
                Logger.LogInfo("  light cell=(" + l.X + "," + l.Y + ") r=" + l.Radius);
            }
        }

        private void TerrainTest()
        {
            if (!Services.TryGet<GameTerrain>(out var terrain)) { Logger.LogWarning("no terrain"); return; }
            var grid = (MarchingSquaresGrid)Field(terrain, "_marchingSquaresGrid");
            if (grid == null) { Logger.LogWarning("no grid"); return; }
            Logger.LogInfo("terraintest: terrainPos=" + terrain.transform.position + " gridPos=" + grid.transform.position
                + " w=" + grid.width + " h=" + grid.height + " cells=" + (terrain.Cells?.Length ?? -1));
            if (!Services.TryGet<DataRegistryManager>(out var drm)) return;
            var flesh = drm.dataRegistry.items.FirstOrDefault(i => i.name == "Flesh Tile")
                        ?? drm.dataRegistry.items.FirstOrDefault(i => i.name == "Flesh Block");
            if (flesh == null) { Logger.LogWarning("no flesh item"); return; }
            int idx = grid.GetTerrainBlockIndex(flesh.terrainBlock);
            Logger.LogInfo("terraintest: flesh item='" + flesh.name + "' block='" + (flesh.terrainBlock ? flesh.terrainBlock.name : "null") + "' paletteIndex=" + idx);

            Vector2 center = new Vector2(0f, -250f);
            var cell = grid.WorldToCell(center);
            bool got = grid.TryGetCell(cell.x, cell.y, out var data);
            Logger.LogInfo("terraintest: WorldToCell(" + center + ")=" + cell + " tryGet=" + got + " index=" + data.index);

            bool direct = grid.SetTerrainID(center, idx + 1);
            got = grid.TryGetCell(cell.x, cell.y, out data);
            Logger.LogInfo("terraintest: grid.SetTerrainID(" + center + "," + (idx + 1) + ")=" + direct + " nowIndex=" + data.index);

            int airCount = terrain.SetTerrainID(center, 0, 1);
            got = grid.TryGetCell(cell.x, cell.y, out data);
            Logger.LogInfo("terraintest: terrain.SetTerrainID air count=" + airCount + " nowIndex=" + data.index);

            int fleshCount = terrain.SetTerrain(center, flesh.terrainBlock, 1);
            got = grid.TryGetCell(cell.x, cell.y, out data);
            Logger.LogInfo("terraintest: terrain.SetTerrain flesh count=" + fleshCount + " nowIndex=" + data.index);
        }

        private void ItemsRu()
        {
            if (!Services.TryGet<DataRegistryManager>(out var drm) || drm.dataRegistry == null) return;
            foreach (var item in drm.dataRegistry.items)
            {
                if (item.modulePrefabs == null || item.modulePrefabs.Length == 0) continue;
                string loc = "";
                try
                {
                    var m = item.ItemName.GetType().GetMethod("GetLocalizedString", Type.EmptyTypes);
                    if (m != null) loc = (string)m.Invoke(item.ItemName, null);
                }
                catch { }
                Logger.LogInfo("itemru '" + item.name + "' -> '" + loc + "'");
            }
        }

        private void SetUIDocuments(bool enabled)
        {
            var docs = UnityEngine.Object.FindObjectsByType<UIDocument>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var d in docs) d.enabled = enabled;
            Logger.LogInfo("UIDocuments " + (enabled ? "shown" : "hidden") + " (" + docs.Length + ")");
        }

        private void CloseUI()
        {
            try
            {
                var bm = UnityEngine.Object.FindObjectsByType<BuildMenuUIController>(FindObjectsSortMode.None).FirstOrDefault();
                if (bm != null)
                {
                    var m = typeof(BuildMenuUIController).GetMethod("Close", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    m?.Invoke(bm, null);
                    Logger.LogInfo("build menu closed");
                }
            }
            catch (Exception e) { Logger.LogWarning("closeui: " + e.Message); }
        }

        private void TerrainTest2()
        {
            if (!Services.TryGet<GameTerrain>(out var terrain)) return;
            var grid = (MarchingSquaresGrid)Field(terrain, "_marchingSquaresGrid");
            if (!Services.TryGet<DataRegistryManager>(out var drm)) return;
            var flesh = drm.dataRegistry.items.FirstOrDefault(i => i.name == "Flesh Block");
            if (flesh == null || flesh.terrainBlock == null) { Logger.LogWarning("tt2: no Flesh Block"); return; }
            int idx = grid.GetTerrainBlockIndex(flesh.terrainBlock);
            Logger.LogInfo("tt2: block='" + flesh.terrainBlock.name + "' idx=" + idx + " terrainPos=" + terrain.transform.position);

            CheckCell(terrain, grid, "center", new Vector2(0f, -250f));
            CheckCell(terrain, grid, "floor", new Vector2(0f, -254f));
            CheckCell(terrain, grid, "leftwall", new Vector2(-17f, -250f));

            // direct grid write at center
            var cell = grid.WorldToCell(new Vector2(0f, -250f));
            bool ok = grid.SetTerrainID(new Vector2(0f, -250f), idx + 1);
            grid.TryGetCell(cell.x, cell.y, out var d);
            Logger.LogInfo("tt2: grid.SetTerrainID center -> " + ok + " index=" + d.index);

            // clear floor then flesh via Terrain
            int c1 = terrain.SetTerrainID(new Vector2(0f, -254f), 0, 1);
            CheckCell(terrain, grid, "floorAfterClear", new Vector2(0f, -254f));
            int c2 = terrain.SetTerrain(new Vector2(0f, -254f), flesh.terrainBlock, 1);
            CheckCell(terrain, grid, "floorAfterFlesh", new Vector2(0f, -254f));
            Logger.LogInfo("tt2: terrain clear=" + c1 + " flesh=" + c2);

            // direct grid write on floor
            bool ok2 = grid.SetTerrainID(new Vector2(0f, -254f), idx + 1);
            CheckCell(terrain, grid, "floorAfterDirect", new Vector2(0f, -254f));
            Logger.LogInfo("tt2: grid.SetTerrainID floor -> " + ok2);
        }

        private void CheckCell(GameTerrain terrain, MarchingSquaresGrid grid, string label, Vector2 pos)
        {
            var cell = grid.WorldToCell(pos);
            bool got = grid.TryGetCell(cell.x, cell.y, out var d);
            var block = grid.GetTerrainBlockAtPosition(pos);
            Logger.LogInfo("tt2: " + label + " pos=" + pos + " cell=" + cell + " got=" + got + " index=" + d.index
                + " block=" + (block != null ? block.name : "null") + " indestructible=" + (block != null && block.IsIndestructible));
        }

        private void DumpModules()
        {
            var em = World.DefaultGameObjectInjectionWorld.EntityManager;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<ModuleComponent>(), ComponentType.ReadOnly<GridOccupant>(), ComponentType.ReadOnly<LocalTransform>());
            var ents = q.ToEntityArray(Allocator.Temp);
            var registry = Services.TryGet<DataRegistryManager>(out var drm) ? drm : null;
            Logger.LogInfo("modules: " + ents.Length);
            foreach (var e in ents.ToArray())
            {
                var mc = em.GetComponentData<ModuleComponent>(e);
                var go = em.GetComponentData<GridOccupant>(e);
                var lt = em.GetComponentData<LocalTransform>(e);
                var item = registry?.GetItem(mc.ItemID);
                Logger.LogInfo("  e" + e.Index + " item='" + (item != null ? item.name : "?") + "' size=" + go.moduleSize + " off=" + go.moduleOffset + " pos=" + lt.Position);
            }
            ents.Dispose();
            q.Dispose();
        }

        private void SpawnModule(string[] parts)
        {
            if (parts.Length < 4) return;
            string itemName = string.Join(" ", parts.Skip(1).Take(parts.Length - 3));
            float x = float.Parse(parts[parts.Length - 2], System.Globalization.CultureInfo.InvariantCulture);
            float y = float.Parse(parts[parts.Length - 1], System.Globalization.CultureInfo.InvariantCulture);
            if (!Services.TryGet<DataRegistryManager>(out var drm)) return;
            var item = drm.dataRegistry.items.FirstOrDefault(i => i.name == itemName);
            if (item == null) { Logger.LogWarning("item not found: " + itemName); return; }
            var mods = ItemToModuleSystem.GetModulesFromItem(item.GetID());
            if (mods == null || mods.Count == 0) { Logger.LogWarning("no prefabs for " + itemName); return; }
            var em = World.DefaultGameObjectInjectionWorld.EntityManager;
            var e = em.Instantiate(mods[0]);
            var lt = em.GetComponentData<LocalTransform>(e);
            lt.Position = new float3(x, y, lt.Position.z);
            em.SetComponentData(e, lt);
            if (em.HasComponent<GridOccupant>(e))
            {
                var go = em.GetComponentData<GridOccupant>(e);
                go.isDirty = true;
                em.SetComponentData(e, go);
            }
            Logger.LogInfo("spawned " + itemName + " at " + x + "," + y + " e" + e.Index);
        }

        private void SetCamera(string[] parts)
        {
            if (parts.Length < 4) return;
            float x = float.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            float y = float.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
            float size = float.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture);
            var cam = GameCamera();
            if (cam == null) return;
            var t = cam.transform;
            t.position = new Vector3(x, y, t.position.z);
            cam.orthographicSize = size;
            var cc = cam.GetComponent("CameraController");
            if (cc != null)
            {
                var f = cc.GetType().GetField("_targetSize", BindingFlags.Instance | BindingFlags.NonPublic);
                if (f != null) f.SetValue(cc, size);
            }
            Logger.LogInfo("camera " + t.position + " size=" + size);
        }

        private void FindOpen()
        {
            if (!Services.TryGet<GameTerrain>(out var terrain)) return;
            var cells = terrain.Cells;
            var grid = Field(terrain, "_marchingSquaresGrid");
            int w = (int)Field(grid, "width");
            int h = (int)Field(grid, "height");
            var pos = terrain.transform.position;
            int best = -1, bx = w / 2, by = h / 2;
            for (int y = 24; y < h - 24; y += 12)
            {
                for (int x = 24; x < w - 24; x += 12)
                {
                    int open = 0;
                    for (int j = -8; j < 8; j += 2)
                        for (int i = -8; i < 8; i += 2)
                            if (!cells[(y + j) * w + (x + i)].IsSolid()) open++;
                    if (open > best) { best = open; bx = x; by = y; }
                }
            }
            int wx = bx + (int)pos.x;
            int wy = by + (int)pos.y;
            Logger.LogInfo("findopen: " + wx + "," + wy + " open=" + best);
            SetCamera(new[] { "cam", wx.ToString(), wy.ToString(), "14" });
        }
    }
}
