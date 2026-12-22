using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx;
using HarmonyLib;
using NuclearOption.Networking;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace A19JConversion
{
    [BepInPlugin(Guid, "A-19J Jet Conversion", Version)]
    [BepInProcess("NuclearOption.exe")]
    [BepInDependency("com.nikkorap.blueprinter", "2.2.1")]
    public sealed partial class A19JPlugin : BaseUnityPlugin
    {
        public const string Guid = "local.a19j.jetconversion";
        public const string Version = "0.3.0";
        public const string AircraftKey = "A19J";
        // A deterministic identity distinct from the stock aircraft. Registration
        // refuses to proceed on a collision, instead of changing another prefab.
        private const int PrefabHash = 0x4131394A;
        private static A19JPlugin instance;
        internal static AircraftDefinition Variant;
        internal static AircraftDefinition Original;
        private GameObject storage;
        private Harmony harmony;
        private bool building;
        private bool spawnValidationFailed;
        private static bool offlineConfigured;
        private static bool sessionConfigured;
        private static readonly HashSet<FactionHQ> sharedStockFactions = new HashSet<FactionHQ>();
        private static readonly HashSet<FactionHQ> inheritedRestrictions = new HashSet<FactionHQ>();
        private static readonly HashSet<FactionHQ> servicingRequests = new HashSet<FactionHQ>();
        private static readonly Dictionary<FactionHQ, bool> authoredStock = new Dictionary<FactionHQ, bool>();
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private void Awake()
        {
            instance = this;
            harmony = new Harmony(Guid);
            InstallMultiplayer();
            harmony.Patch(AccessTools.Method(typeof(Hangar), "Awake"), postfix: new HarmonyMethod(typeof(A19JPlugin), nameof(HangarAwake)));
            // Both StartHostAsync and StartClient pass through this shared boundary.
            // In particular, an online listen host is NOT an offline session.
            harmony.Patch(AccessTools.Method(typeof(NetworkManagerNuclearOption), "ConfigureNetwork"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(NetworkConfigured)));
            harmony.Patch(AccessTools.Method(typeof(NetworkManagerNuclearOption), "StopAsync"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(SessionStopped)));
            harmony.Patch(AccessTools.Method(typeof(NetworkManagerNuclearOption), "ServerStopped"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(SessionStopped)));
            harmony.Patch(AccessTools.Method(typeof(NetworkManagerNuclearOption), "ClientDisconnected"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(SessionStopped)));
            harmony.Patch(AccessTools.Method(typeof(Spawner), "SpawnAircraft"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(GuardAircraftSpawn)));
            harmony.Patch(AccessTools.Method(typeof(FactionHQ), "OnMissionLoad"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(BeginFactionLoad)), postfix: new HarmonyMethod(typeof(A19JPlugin), nameof(FactionLoaded)));
            harmony.Patch(AccessTools.Method(typeof(FactionHQ), "OnDestroy"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(FactionLoading)));
            harmony.Patch(AccessTools.Method(typeof(FactionHQ), "ModifyUnitSupply"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(SupplyChanging)), postfix: new HarmonyMethod(typeof(A19JPlugin), nameof(SupplyChanged)));
            harmony.Patch(AccessTools.Method(typeof(FactionHQ), "GetUnitSupply"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(SupplyReading)));
            harmony.Patch(AccessTools.Method(typeof(FactionHQ), "AddSupplyUnit"), postfix: new HarmonyMethod(typeof(A19JPlugin), nameof(SupplyDelivered)));
            Blueprinter.Api.StateChanged += OnBlueprinterState;
            SceneManager.sceneLoaded += OnSceneLoaded;
            if (Blueprinter.Api.CurrentState == Blueprinter.Api.State.Ready) OnBlueprinterState(Blueprinter.Api.State.Ready);
            if (Environment.GetEnvironmentVariable("A19J_VALIDATE") == "1")
            {
                // The explicit test harness needs client scenes even with the
                // null graphics device. Suppress dedicated-server auto-start only
                // in this disposable test process, before any server is created.
                AccessTools.Field(typeof(GameManager), "IsHeadless").SetValue(null, false);
                var dedicated = AccessTools.TypeByName("NuclearOption.DedicatedServer.DedicatedServerManager");
                AccessTools.Field(dedicated, "AutoRun").SetValue(null, false);
                harmony.Patch(AccessTools.Method(dedicated, "Awake"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(SkipValidationDedicatedStart)));
                harmony.Patch(AccessTools.Method(dedicated, "Start"), prefix: new HarmonyMethod(typeof(A19JPlugin), nameof(SkipValidationDedicatedStart)));
                InstallValidationIsolation();
                Application.runInBackground = true;
                Logger.LogInfo("A19J background validation mode enabled.");
                StartCoroutine(ValidationMode());
            }
        }

        private void OnDestroy()
        {
            Blueprinter.Api.StateChanged -= OnBlueprinterState;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            harmony?.UnpatchSelf();
        }

        private void OnBlueprinterState(Blueprinter.Api.State state)
        {
            if (state == Blueprinter.Api.State.Ready) StartCoroutine(BuildAfterEncyclopediaLoad());
        }

        private static bool SkipValidationDedicatedStart() { return false; }

        private IEnumerator BuildAfterEncyclopediaLoad()
        {
            float deadline = Time.realtimeSinceStartup + 180f;
            while (Encyclopedia.i == null && Time.realtimeSinceStartup < deadline) yield return null;
            if (Encyclopedia.i != null) Build();
            else Logger.LogError("A19J initialization failed: encyclopedia did not finish loading.");
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (Variant != null)
            {
                AddToLoadedHangars();
                if (sessionConfigured)
                    foreach (var hq in Resources.FindObjectsOfTypeAll<FactionHQ>())
                        if (hq.gameObject.scene.isLoaded) FactionLoaded(hq);
            }
        }

        private static FieldInfo FindField(Type type, string name)
        {
            for (var t = type; t != null; t = t.BaseType)
            {
                var field = t.GetField(name, Fields | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            throw new MissingFieldException(type.FullName, name);
        }

        private static T Get<T>(object target, string field)
        {
            var value = FindField(target.GetType(), field).GetValue(target);
            if (value == null) return default(T);
            if (value is T typed) return typed;
            throw new InvalidCastException(target.GetType().Name + "." + field + " is " + value.GetType().Name + ", expected " + typeof(T).Name);
        }
        private static void Set(object target, string field, object value) => FindField(target.GetType(), field).SetValue(target, value);

        private static void CopyEngineSettings(Turbojet source, Turbojet target)
        {
            // Copy only Unity-serialized Turbojet settings; delegates, live state,
            // controls and network objects are deliberately not copied.
            foreach (var field in typeof(Turbojet).GetFields(Fields | BindingFlags.DeclaredOnly))
            {
                if (field.IsStatic || field.IsInitOnly || field.IsNotSerialized) continue;
                if (!field.IsPublic && !field.IsDefined(typeof(SerializeField), true)) continue;
                object value = field.GetValue(source);
                if (value is AnimationCurve curve)
                    value = new AnimationCurve(curve.keys) { preWrapMode = curve.preWrapMode, postWrapMode = curve.postWrapMode };
                else if (value is Array array) value = array.Clone();
                field.SetValue(target, value);
            }
        }

        private static void CopyAudio(AudioSource source, AudioSource target)
        {
            target.clip = source.clip;
            target.outputAudioMixerGroup = source.outputAudioMixerGroup;
            target.volume = source.volume;
            target.pitch = source.pitch;
            target.loop = source.loop;
            target.playOnAwake = source.playOnAwake;
            target.spatialBlend = source.spatialBlend;
            target.dopplerLevel = source.dopplerLevel;
            target.rolloffMode = source.rolloffMode;
            target.minDistance = source.minDistance;
            target.maxDistance = source.maxDistance;
            target.priority = source.priority;
            foreach (AudioSourceCurveType type in Enum.GetValues(typeof(AudioSourceCurveType)))
            {
                var curve = source.GetCustomCurve(type);
                if (curve != null) target.SetCustomCurve(type, new AnimationCurve(curve.keys));
            }
        }

        private static readonly string[] FlightAudioFields = {
            "turbineAirAudio", "intakeAirAudio", "intakeAirDistantAudio",
            "exhaustAirMinAudio", "exhaustAirMaxAudio", "exhaustAirDistantAudio"
        };

        private static void ConfigureFlightAudio(Aircraft target, Aircraft donor)
        {
            // 0.35 moved jet airflow/exhaust mixing onto Aircraft. Borrow the
            // Compass settings and clips, but create separate local sources.
            foreach (string field in FlightAudioFields)
            {
                var source = Get<AudioSource>(donor, field);
                if (source == null) throw new InvalidOperationException("Compass jet audio missing: " + field);
                var child = new GameObject("A19J_" + field);
                child.transform.SetParent(target.transform, false);
                child.transform.localPosition = donor.transform.InverseTransformPoint(source.transform.position);
                var local = child.AddComponent<AudioSource>();
                CopyAudio(source, local);
                Set(target, field, local);
            }
            foreach (string field in new[] { "turbineAirInteriorSound", "turbineAirExteriorSound", "turbineAirBasePitch", "turbineAirPitchRange", "flightSoundVolume" })
                FindField(typeof(Aircraft), field).SetValue(target, FindField(typeof(Aircraft), field).GetValue(donor));
            var oldDistant = Get<AudioSource>(target, "distantAudio");
            if (oldDistant != null) { oldDistant.enabled = false; oldDistant.playOnAwake = false; }
            Set(target, "nozzles", target.GetComponentsInChildren<JetNozzle>(true));
            Set(target, "useDirectionalAudio", true);
        }

        private void Build()
        {
            if (Variant != null || building) return;
            building = true;
            AircraftDefinition definition = null;
            try
            {
                var encyclopedia = Encyclopedia.i;
                Original = encyclopedia.aircraft.Single(x => x.jsonKey == "CAS1");
                var compass = encyclopedia.aircraft.Single(x => x.jsonKey == "trainer");
                if (encyclopedia.aircraft.Any(x => x.jsonKey == AircraftKey))
                    throw new InvalidOperationException("An aircraft already uses key A19J.");
                if (Resources.FindObjectsOfTypeAll<Mirage.NetworkIdentity>().Any(x => x.PrefabHash == PrefabHash))
                    throw new InvalidOperationException("The A-19J prefab identity is already in use.");

                // Build under an inactive parent so no aircraft/engine lifecycle
                // methods run until a normal game spawn clones the finished prefab.
                storage = new GameObject("A19J_PrefabStorage");
                storage.SetActive(false);
                Object.DontDestroyOnLoad(storage);
                var prefab = Object.Instantiate(Original.unitPrefab, storage.transform, false);
                prefab.name = AircraftKey;
                prefab.SetActive(true);

                definition = Object.Instantiate(Original);
                definition.name = AircraftKey;
                definition.jsonKey = AircraftKey;
                definition.code = "A-19J";
                definition.unitName = "A-19J";
                definition.WorkshopTag = "A-19J";
                definition.description = "A jet-powered A-19 attack variant. Twin non-afterburning jets retain the Brawler's weapons, armour and redundant airframe systems, with subsonic strike performance.";
                definition.unitPrefab = prefab;
                definition.aircraftParameters = Object.Instantiate(Original.aircraftParameters);
                definition.aircraftParameters.name = "A19JParameters";
                definition.aircraftParameters.aircraftName = "A-19J";
                definition.aircraftParameters.maxSpeed = 255f;
                definition.aircraftParameters.cruiseThrottle = 0.78f;
                definition.aircraftInfo.maxSpeed = 920f;
                Set(prefab.GetComponent<Aircraft>(), "definition", definition);
                prefab.GetComponent<Mirage.NetworkIdentity>().PrefabHash = PrefabHash;

                var donors = compass.unitPrefab.GetComponentsInChildren<Turbojet>(true);
                var originalEngines = prefab.GetComponentsInChildren<TurbineEngine>(true);
                if (donors.Length != 2 || originalEngines.Length != 2)
                    throw new InvalidOperationException("Expected two A-19 propfan engines and two Compass jets.");

                foreach (var oldEngine in originalEngines)
                {
                    bool left = oldEngine.name.EndsWith("_L", StringComparison.Ordinal);
                    var donor = donors.Single(x => x.name.EndsWith(left ? "_L" : "_R", StringComparison.Ordinal));
                    ConvertEngine(prefab, oldEngine, donor, left);
                }
                ConfigureFlightAudio(prefab.GetComponent<Aircraft>(), compass.unitPrefab.GetComponent<Aircraft>());
                ValidatePrefab(definition);

                Variant = definition;
                prefab.GetComponent<Mirage.NetworkIdentity>().ClearNetworkBehaviourCache();
                SetAvailability(true);
                RegisterNetworkPrefab();
                Logger.LogInfo("A19J BUILD CHECK PASSED: separate A-19J registered for host/client spawning; 2 jets, no propfans, original A-19 unchanged.");
                Logger.LogInfo("A19J EXHAUST VISUAL CHECK PASSED: complete housings, circular lips and recessed interiors registered at near and distant LODs.");
                Logger.LogInfo("A19J settings: 2 x 48 kN, no afterburners, stock A-19 weapons/armour; single-player flight validation required.");
            }
            catch (Exception ex)
            {
                Logger.LogError("A19J was not enabled: " + ex);
                if (storage != null) Object.Destroy(storage);
                if (definition != null) Object.Destroy(definition);
            }
            finally { building = false; }
        }

        private static void ConvertEngine(GameObject prefab, TurbineEngine oldEngine, Turbojet donor, bool left)
        {
            var engineObject = oldEngine.gameObject;
            var enginePart = engineObject.GetComponent<UnitPart>();
            var fan = engineObject.GetComponentInChildren<PropFan>(true);
            if (enginePart == null || fan == null) throw new InvalidOperationException("A-19 engine damage part or fan missing.");
            var hub = fan.transform;
            var hubPart = hub.GetComponent<UnitPart>();
            if (hubPart == null) throw new InvalidOperationException("A-19 hub damage part missing.");
            foreach (var system in Get<ParticleSystem[]>(oldEngine, "heatHazeParticles"))
                if (system != null) system.gameObject.SetActive(false);

            foreach (Transform child in hub)
                child.gameObject.SetActive(false);
            var hubFilter = hub.GetComponent<MeshFilter>();
            if (hubFilter != null) hubFilter.sharedMesh = null;
            var fanAudio = hub.GetComponent<AudioSource>();
            if (fanAudio != null) { fanAudio.enabled = false; fanAudio.playOnAwake = false; }
            foreach (var strike in hub.GetComponentsInChildren<PropStrikeDetector>(true)) Object.DestroyImmediate(strike);
            Object.DestroyImmediate(fan);
            foreach (var transmission in engineObject.GetComponents<Transmission>()) Object.DestroyImmediate(transmission);
            Object.DestroyImmediate(oldEngine);

            var jet = engineObject.AddComponent<Turbojet>();
            CopyEngineSettings(donor, jet);
            var audio = engineObject.GetComponent<AudioSource>();
            // 0.35 split the old turbineAudio into spool and intake sources.
            // Own both sources on the cloned airframe: retaining the donor's
            // references would change or play sounds on the stock Compass.
            CopyAudio(Get<AudioSource>(donor, "turbineSpoolAudio"), audio);
            Set(jet, "turbineSpoolAudio", audio);
            var intakeObject = new GameObject(left ? "A19J_intake_audio_L" : "A19J_intake_audio_R");
            intakeObject.transform.SetParent(engineObject.transform, false);
            var intake = intakeObject.AddComponent<AudioSource>();
            CopyAudio(Get<AudioSource>(donor, "turbineIntakeAudio"), intake);
            Set(jet, "turbineIntakeAudio", intake);

            var donorNozzle = Get<JetNozzle[]>(donor, "nozzles").Single();
            var nozzleObject = Object.Instantiate(donorNozzle.gameObject, hub, false);
            nozzleObject.name = left ? "A19J_nozzle_L" : "A19J_nozzle_R";
            // Match the existing nacelle opening, keeping its original intake,
            // texture and damage part. The donor mesh extends forward internally.
            var desiredPosition = new Vector3(0f, 0f, -1.90f);
            nozzleObject.transform.localPosition = hub.InverseTransformPoint(engineObject.transform.TransformPoint(desiredPosition));
            nozzleObject.transform.localRotation = Quaternion.identity;
            nozzleObject.transform.localScale = new Vector3(0.75f, 0.75f, 0.40f);
            // The Compass attaches its tail surfaces under the nozzle part.
            // Keep only the exhaust/heat-haze children, never those surfaces.
            foreach (Transform child in nozzleObject.transform.Cast<Transform>().ToArray())
                if (!child.name.StartsWith("nozzletransform_", StringComparison.Ordinal) && !child.name.Contains("lod1"))
                    Object.DestroyImmediate(child.gameObject);
            // The donor exhaust is shaped to join a different fuselage. Replace
            // its exterior mesh with a complete round housing fitted to this nacelle.
            // Keep its original thrust transform, sound and particle systems.
            foreach (var renderer in nozzleObject.GetComponentsInChildren<MeshRenderer>(true))
                Object.DestroyImmediate(renderer);
            AddExhaustHousing(engineObject.transform, nozzleObject.transform, left);
            foreach (var part in nozzleObject.GetComponentsInChildren<UnitPart>(true)) Object.DestroyImmediate(part);
            var nozzle = nozzleObject.GetComponent<JetNozzle>();
            Set(nozzle, "part", hubPart);
            Set(nozzle, "turbojet", jet);
            Set(nozzle, "engine", null);
            Set(nozzle, "vectorTransforms", Array.Empty<Transform>());
            Set(nozzle, "afterburners", Array.CreateInstance(FindField(typeof(JetNozzle), "afterburners").FieldType.GetElementType(), 0));
            Set(jet, "nozzles", new[] { nozzle });
            Set(jet, "criticalParts", new[] { enginePart, hubPart });
            Set(jet, "vectoringTransforms", Array.Empty<Transform>());
            Set(jet, "thrustVectoring", Vector3.zero);
            Set(jet, "splitThrustFactor", 0f);
            Set(jet, "maxSpeed", 235f);
            Set(jet, "fuelConsumptionMin", Get<float>(donor, "fuelConsumptionMin") * (48000f / donor.maxThrust));
            Set(jet, "fuelConsumptionMax", Get<float>(donor, "fuelConsumptionMax") * (48000f / donor.maxThrust));
            Set(jet, "failureMessage", left ? "LEFT ENGINE FIRE" : "RIGHT ENGINE FIRE");
            jet.maxThrust = 48000f;
            AddNozzleToLods(prefab, nozzleObject);
            var aircraft = prefab.GetComponent<Aircraft>();
            var exterior = Get<Renderer[]>(aircraft, "exteriorRenderers") ?? Array.Empty<Renderer>();
            Set(aircraft, "exteriorRenderers", exterior.Concat(nozzleObject.GetComponentsInChildren<MeshRenderer>(true)).Distinct().ToArray());
            var globalParticles = prefab.GetComponent<SetGlobalParticles>();
            if (globalParticles != null)
            {
                var systems = Get<List<ParticleSystem>>(globalParticles, "systems") ?? new List<ParticleSystem>();
                Set(globalParticles, "systems", systems.Concat(nozzleObject.GetComponentsInChildren<ParticleSystem>(true)).Distinct().ToList());
            }
        }

        private static readonly Vector2[] FairingProfile =
        {
            // Engine-local axial position, radius. The closed profile gives the
            // housing both an outside and an inside, including the exhaust lip.
            new Vector2(-1.28f, 0.525f), new Vector2(-1.32f, 0.550f),
            new Vector2(-1.46f, 0.550f), new Vector2(-1.51f, 0.540f),
            new Vector2(-1.73f, 0.500f), new Vector2(-1.98f, 0.450f),
            new Vector2(-2.24f, 0.407f), new Vector2(-2.36f, 0.400f),
            new Vector2(-2.39f, 0.386f), new Vector2(-2.39f, 0.345f),
            new Vector2(-2.35f, 0.335f), new Vector2(-1.55f, 0.360f),
            new Vector2(-1.28f, 0.495f)
        };
        private static readonly Vector2[] LipProfile =
        {
            new Vector2(-2.32f, 0.404f), new Vector2(-2.37f, 0.402f),
            new Vector2(-2.405f, 0.386f), new Vector2(-2.405f, 0.345f),
            new Vector2(-2.37f, 0.332f), new Vector2(-2.32f, 0.336f)
        };
        private static readonly Vector2[] LinerProfile =
        {
            new Vector2(-2.34f, 0.333f), new Vector2(-1.70f, 0.352f),
            new Vector2(-1.70f, 0.348f), new Vector2(-2.34f, 0.329f)
        };
        private static readonly Vector2[] CoreProfile =
        {
            new Vector2(-1.69f, 0.350f), new Vector2(-1.72f, 0.350f),
            new Vector2(-1.72f, 0.125f), new Vector2(-1.93f, 0.072f),
            new Vector2(-2.05f, 0.022f), new Vector2(-2.06f, 0.001f),
            new Vector2(-1.69f, 0.001f)
        };

        private static Material ExhaustMaterial(string name, Color color, float metallic, float smoothness)
        {
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) throw new InvalidOperationException("The game's standard lit shader was not found.");
            var material = new Material(shader) { name = "A19J_" + name };
            material.SetColor("_BaseColor", color);
            material.SetFloat("_Metallic", metallic);
            material.SetFloat("_Smoothness", smoothness);
            material.enableInstancing = true;
            return material;
        }

        private static void AddExhaustHousing(Transform engine, Transform nozzle, bool left)
        {
            var fairing = ExhaustMaterial("ExhaustFairing", new Color(0.18f, 0.19f, 0.20f, 1f), 0.72f, 0.38f);
            var lip = ExhaustMaterial("ExhaustLip", new Color(0.30f, 0.29f, 0.27f, 1f), 0.88f, 0.47f);
            var liner = ExhaustMaterial("ExhaustLiner", new Color(0.052f, 0.056f, 0.060f, 1f), 0.55f, 0.24f);
            var core = ExhaustMaterial("ExhaustCore", new Color(0.075f, 0.072f, 0.068f, 1f), 0.65f, 0.30f);
            for (int lod = 0; lod < 2; ++lod)
            {
                int segments = lod == 0 ? 96 : 32;
                string suffix = (left ? "_L" : "_R") + (lod == 0 ? "" : "_lod1");
                AddLathedSurface(engine, nozzle, "A19J_fairing" + suffix, FairingProfile, segments, fairing);
                AddLathedSurface(engine, nozzle, "A19J_lip" + suffix, LipProfile, segments, lip);
                AddLathedSurface(engine, nozzle, "A19J_liner" + suffix, LinerProfile, segments, liner);
                AddLathedSurface(engine, nozzle, "A19J_core" + suffix, CoreProfile, segments, core);
            }
        }

        private static void AddLathedSurface(Transform engine, Transform parent, string name, Vector2[] profile, int segments, Material material)
        {
            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            var uv = new List<Vector2>();
            // Each profile span has its own vertices, preserving deliberate bevel
            // edges; circumference normals are continuous across the closing seam.
            for (int span = 0; span < profile.Length; ++span)
            {
                var a = profile[span];
                var b = profile[(span + 1) % profile.Length];
                int start = vertices.Count;
                for (int i = 0; i <= segments; ++i)
                {
                    float angle = 2f * Mathf.PI * i / segments;
                    foreach (var p in new[] { a, b })
                    {
                        var point = new Vector3(Mathf.Cos(angle) * p.y, Mathf.Sin(angle) * p.y, p.x);
                        vertices.Add(parent.InverseTransformPoint(engine.TransformPoint(point)));
                        uv.Add(new Vector2((float)i / segments, p.x));
                    }
                }
                for (int i = 0; i < segments; ++i)
                {
                    int n = start + i * 2;
                    triangles.AddRange(new[] { n, n + 1, n + 2, n + 2, n + 1, n + 3 });
                }
            }
            var mesh = new Mesh { name = name };
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uv);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            // The duplicated UV seam must not create a visible lighting split.
            var normals = mesh.normals;
            int stride = (segments + 1) * 2;
            for (int span = 0; span < profile.Length; ++span)
                for (int edge = 0; edge < 2; ++edge)
                {
                    int first = span * stride + edge, last = first + segments * 2;
                    normals[first] = normals[last] = (normals[first] + normals[last]).normalized;
                }
            mesh.normals = normals;
            mesh.RecalculateBounds();
            var part = new GameObject(name);
            part.layer = parent.gameObject.layer;
            part.transform.SetParent(parent, false);
            part.AddComponent<MeshFilter>().sharedMesh = mesh;
            part.AddComponent<MeshRenderer>().sharedMaterial = material;
        }

        private static void AddNozzleToLods(GameObject prefab, GameObject nozzle)
        {
            var group = AircraftLodGroup(prefab);
            var levels = group.GetLODs();
            var meshes = nozzle.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < levels.Length; ++i)
            {
                var additional = meshes.Where(r => i == 0
                    ? !r.name.Contains("lod1")
                    : r.name.Contains("lod1")).Cast<Renderer>();
                levels[i].renderers = levels[i].renderers.Concat(additional).ToArray();
            }
            group.SetLODs(levels);
        }

        private static LODGroup AircraftLodGroup(GameObject prefab)
        {
            var groups = prefab.GetComponentsInChildren<LODGroup>(true);
            if (groups.Length == 1) return groups[0];
            throw new InvalidOperationException("Expected one A-19 LOD group, found " + groups.Length
                + ". Root components: " + string.Join(", ", prefab.GetComponents<Component>().Select(x => x == null ? "missing" : x.GetType().FullName)));
        }

        private static void ValidatePrefab(AircraftDefinition definition)
        {
            var prefab = definition.unitPrefab;
            if (definition == Original || prefab == Original.unitPrefab || definition.aircraftParameters == Original.aircraftParameters)
                throw new InvalidOperationException("Variant must own its definition, parameters and prefab.");
            if (prefab.GetComponentsInChildren<PropFan>(true).Length != 0 || prefab.GetComponentsInChildren<TurbineEngine>(true).Length != 0)
                throw new InvalidOperationException("A propeller engine remained in the jet variant.");
            var jets = prefab.GetComponentsInChildren<Turbojet>(true);
            if (jets.Length != 2) throw new InvalidOperationException("A-19J requires two jets.");
            var aircraft = prefab.GetComponent<Aircraft>();
            foreach (string field in FlightAudioFields)
            {
                var source = Get<AudioSource>(aircraft, field);
                if (source == null || source.clip == null || !source.transform.IsChildOf(prefab.transform))
                    throw new InvalidOperationException("Aircraft flight audio is missing or foreign: " + field);
            }
            if (!Get<bool>(aircraft, "useDirectionalAudio") || Get<JetNozzle[]>(aircraft, "nozzles").Length != 2)
                throw new InvalidOperationException("Directional jet audio was not configured.");
            foreach (var jet in jets)
            {
                foreach (string audioField in new[] { "turbineSpoolAudio", "turbineIntakeAudio" })
                {
                    var source = Get<AudioSource>(jet, audioField);
                    if (source == null || !source.transform.IsChildOf(prefab.transform) || source.clip == null)
                        throw new InvalidOperationException("Jet audio is missing or references another aircraft: " + audioField);
                }
                var parts = Get<UnitPart[]>(jet, "criticalParts");
                if (parts.Length == 0 || parts.Any(x => x == null || !x.transform.IsChildOf(prefab.transform)))
                    throw new InvalidOperationException("Engine has a missing/foreign damage part.");
                foreach (var nozzle in Get<JetNozzle[]>(jet, "nozzles"))
                {
                    if (nozzle == null || Get<Turbojet>(nozzle, "turbojet") != jet || !nozzle.transform.IsChildOf(prefab.transform))
                        throw new InvalidOperationException("Engine nozzle wiring is invalid.");
                    if (((Array)FindField(typeof(JetNozzle), "afterburners").GetValue(nozzle)).Length != 0)
                        throw new InvalidOperationException("Afterburners are not allowed on A-19J.");
                    var renderers = nozzle.GetComponentsInChildren<MeshRenderer>(true);
                    var lods = AircraftLodGroup(prefab).GetLODs();
                    if (renderers.Length != 8 || renderers.Any(x => x.sharedMaterial == null || x.GetComponent<MeshFilter>().sharedMesh == null))
                        throw new InvalidOperationException("An exhaust housing surface or material is missing.");
                    for (int level = 0; level < lods.Length; ++level)
                    {
                        var expected = renderers.Where(x => x.name.Contains("lod1") == (level > 0));
                        if (expected.Any(x => !lods[level].renderers.Contains(x)))
                            throw new InvalidOperationException("Exhaust housing disappears at a rendering distance.");
                    }
                }
            }
            if (Original.unitPrefab.GetComponentsInChildren<PropFan>(true).Length != 2)
                throw new InvalidOperationException("Original A-19 propfans were changed.");
        }

        private static void ValidateLiveAudio(Aircraft aircraft)
        {
            // Exercise the new native cockpit/exterior switch as well as prefab
            // wiring; headless tests cannot assess the audible mix itself.
            var switchSounds = AccessTools.Method(typeof(Aircraft), "SetCockpitSounds");
            foreach (bool interior in new[] { true, false })
            {
                switchSounds.Invoke(aircraft, new object[] { interior });
                foreach (var jet in aircraft.engineStates.OfType<Turbojet>())
                {
                    var clip = Get<AudioClip>(jet, interior ? "interiorSpoolSound" : "exteriorSpoolSound");
                    if (clip == null || Get<AudioSource>(jet, "turbineSpoolAudio").clip != clip
                        || Get<AudioSource>(jet, "turbineIntakeAudio").enabled == interior)
                        throw new InvalidOperationException("Native engine cockpit/exterior sound switch failed.");
                }
                var flightClip = Get<AudioClip>(aircraft, interior ? "turbineAirInteriorSound" : "turbineAirExteriorSound");
                if (flightClip == null || Get<AudioSource>(aircraft, "turbineAirAudio").clip != flightClip)
                    throw new InvalidOperationException("Native aircraft cockpit/exterior sound switch failed.");
            }
            Debug.Log("A19J AUDIO VALIDATION PASSED: local jet and directional flight sources; native cockpit/exterior clip switching.");
        }

        private static void HangarAwake(Hangar __instance) { AddToHangar(__instance); }
        private static bool IsOfflineSession()
        {
            if (!offlineConfigured || !NetworkManagerNuclearOption.IsLoaded) return false;
            var manager = NetworkManagerNuclearOption.i;
            return manager.Server != null && manager.Server.Active && !manager.Server.Listening
                && manager.Client != null && manager.Client.IsHost;
        }

        private static void NetworkConfigured(SocketType __0)
        {
            offlineConfigured = __0 == SocketType.Offline;
            sessionConfigured = Enum.IsDefined(typeof(SocketType), __0);
            serverCompatible = offlineConfigured;
            SetAvailability(true);
            RegisterNetworkPrefab();
        }

        private static void SessionStopped()
        {
            offlineConfigured = false;
            sessionConfigured = false;
            serverCompatible = false;
            peerCompatibility.Clear();
            foreach (var hq in sharedStockFactions.Concat(inheritedRestrictions).Distinct().ToArray()) FactionLoading(hq);
            authoredStock.Clear();
            AddToLoadedHangars();
        }

        private static void SetAvailability(bool available)
        {
            if (Variant == null) return;
            if (!available)
            {
                foreach (var hq in sharedStockFactions.ToArray()) FactionLoading(hq);
                authoredStock.Clear();
            }
            var encyclopedia = Encyclopedia.i;
            if (available)
            {
                if (!encyclopedia.IndexLookup.Contains(Variant))
                {
                    ((INetworkDefinition)Variant).LookupIndex = encyclopedia.IndexLookup.Count;
                    encyclopedia.IndexLookup.Add(Variant);
                }
                if (!encyclopedia.aircraft.Contains(Variant)) encyclopedia.aircraft.Add(Variant);
                Encyclopedia.Lookup[AircraftKey] = Variant;
            }
            else
            {
                encyclopedia.aircraft.Remove(Variant);
                if (Encyclopedia.Lookup.TryGetValue(AircraftKey, out var entry) && entry == Variant)
                    Encyclopedia.Lookup.Remove(AircraftKey);
                int removed = encyclopedia.IndexLookup.IndexOf(Variant);
                if (removed >= 0)
                {
                    encyclopedia.IndexLookup.RemoveAt(removed);
                    // Restore indices after removing our entry, including definitions
                    // another mod may have appended during the offline session.
                    for (int i = removed; i < encyclopedia.IndexLookup.Count; i++)
                        encyclopedia.IndexLookup[i].LookupIndex = i;
                }
                ((INetworkDefinition)Variant).LookupIndex = -1;
                if (NetworkManagerNuclearOption.IsLoaded)
                    NetworkManagerNuclearOption.i.ClientObjectManager.UnregisterPrefab(Variant.unitPrefab.GetComponent<Mirage.NetworkIdentity>());
            }
            Set(encyclopedia, "aircraftAndVehiclesCache", null);
            AddToLoadedHangars();
        }

        private static bool GuardAircraftSpawn(GameObject __1, ref Aircraft __result)
        {
            if (Variant == null || __1 != Variant.unitPrefab || IsAuthoritySession()) return true;
            __result = null;
            instance.Logger.LogWarning("A-19J spawn blocked: aircraft creation requires an active authoritative server.");
            return false;
        }

        private static void AddToHangar(Hangar hangar)
        {
            if (Variant == null || Original == null) return;
            var list = Get<AircraftDefinition[]>(hangar, "availableAircraft");
            if (list == null) return;
            if (!CanSelectVariant())
            {
                if (list.Contains(Variant)) Set(hangar, "availableAircraft", list.Where(x => x != Variant).ToArray());
                return;
            }
            if (!list.Contains(Original) || list.Contains(Variant)) return;
            Set(hangar, "availableAircraft", list.Concat(new[] { Variant }).ToArray());
        }
        private static void AddToLoadedHangars()
        {
            foreach (var hangar in Resources.FindObjectsOfTypeAll<Hangar>()) AddToHangar(hangar);
        }

        private static void FactionLoading(FactionHQ __instance)
        {
            if (sharedStockFactions.Remove(__instance) && __instance != null && Variant != null && !__instance.AircraftSupply.IsReadOnly)
                __instance.AircraftSupply.Remove(Variant);
            if (inheritedRestrictions.Remove(__instance) && __instance != null)
                __instance.restrictedAircraft.Remove(AircraftKey);
            servicingRequests.Remove(__instance);
            authoredStock.Remove(__instance);
        }

        private static void BeginFactionLoad(FactionHQ __instance, NuclearOption.SavedMission.Mission __0)
        {
            FactionLoading(__instance);
            if (!sessionConfigured) return;
            __0.GetFactionFromHq(__instance, out var settings);
            authoredStock[__instance] = settings.supplies.Any(x => x.UnitType == AircraftKey);
        }

        private static void FactionLoaded(FactionHQ __instance)
        {
            if (__instance == null || Variant == null || Original == null) return;
            if (!IsSupplyAuthority(__instance))
            {
                // Restrictions are ordinary mission-local lists, unlike replicated
                // stock. Keep the client's selection UI aligned without modifying
                // its read-only AircraftSupply dictionary.
                if (sessionConfigured && authoredStock.TryGetValue(__instance, out bool authored) && !authored)
                    InheritFactionRestriction(__instance);
                return;
            }
            if (sharedStockFactions.Contains(__instance)) { SyncSharedStock(__instance); return; }
            // An authored A19J entry, including an explicit zero, remains independent.
            // Legacy missions instead offer A-19J as a conversion of an A-19 airframe.
            if (authoredStock.TryGetValue(__instance, out bool independent))
            {
                if (independent || (__instance.AircraftSupply.TryGetValue(Variant, out var supplied) && supplied.Count > 0)) return;
            }
            else if (__instance.AircraftSupply.ContainsKey(Variant)) return;
            sharedStockFactions.Add(__instance);
            InheritFactionRestriction(__instance);
            SyncSharedStock(__instance);
        }

        private static void InheritFactionRestriction(FactionHQ __instance)
        {
            if (__instance.restrictedAircraft.Contains(Original.jsonKey) && !__instance.restrictedAircraft.Contains(AircraftKey))
            {
                __instance.restrictedAircraft.Add(AircraftKey);
                inheritedRestrictions.Add(__instance);
            }
        }

        private static void SyncSharedStock(FactionHQ hq)
        {
            if (!IsSupplyAuthority(hq) || !sharedStockFactions.Contains(hq)) return;
            int count = hq.AircraftSupply.TryGetValue(Original, out var supply) ? supply.Count : 0;
            if (!hq.AircraftSupply.TryGetValue(Variant, out var current) || current.Count != count)
                hq.AircraftSupply[Variant] = new FactionHQ.RuntimeSupply(count);
        }

        private static void SupplyReading(FactionHQ __instance, UnitDefinition __0)
        {
            if (__0 != Variant) return;
            // Also cover loading orders where the local host was not fully active
            // when the mission-load postfix ran, or the definition was built late.
            if (!sharedStockFactions.Contains(__instance) && authoredStock.ContainsKey(__instance)) FactionLoaded(__instance);
            SyncSharedStock(__instance);
        }

        private static void SupplyChanging(FactionHQ __instance, ref UnitDefinition __0)
        {
            if (IsSupplyAuthority(__instance) && __0 == Variant && sharedStockFactions.Contains(__instance))
                __0 = Original;
        }

        private static void SupplyChanged(FactionHQ __instance) { SyncSharedStock(__instance); }

        private static void SupplyDelivered(FactionHQ __instance, UnitDefinition __0, int __1)
        {
            SyncSharedStock(__instance);
            if (__1 <= 0 || (__0 != Original && __0 != Variant) || !IsSupplyAuthority(__instance)
                || !sharedStockFactions.Contains(__instance) || !servicingRequests.Add(__instance)) return;
            try
            {
                // A stock A-19 factory normally checks only A-19 reservation requests.
                // Retry queued conversions through the native request path once shared
                // stock exists, preserving the requested aircraft and native rank checks.
                var requests = Get<IDictionary>(__instance, "reserveRequests");
                var players = new List<Player>();
                foreach (DictionaryEntry request in requests)
                    if (request.Key is Player player && player != null && Get<AircraftDefinition>(request.Value, "aircraftDefinition") == Variant)
                        players.Add(player);
                foreach (var player in players.OrderByDescending(x => x.PlayerScore))
                {
                    if (__instance.GetUnitSupply(Variant) <= 0) break;
                    // Match the native AddSupplyUnit queue filter in this game version.
                    if (player.CanAffordAirframe(Variant)) continue;
                    requests.Remove(player);
                    __instance.RequestReservedAirframe(player, Variant);
                }
            }
            finally { servicingRequests.Remove(__instance); }
        }

        private void ValidateFactionInventory()
        {
            // Isolated native components in the explicit headless test process.
            // These inactive fixtures never open a socket or enter a live mission.
            var manager = NetworkManagerNuclearOption.i;
            var hqObject = new GameObject("A19J_Inventory_Test_HQ");
            hqObject.SetActive(false);
            var hqIdentity = hqObject.AddComponent<Mirage.NetworkIdentity>();
            var hq = hqObject.AddComponent<FactionHQ>();
            var factoryObject = new GameObject("A19J_Inventory_Test_Factory");
            factoryObject.SetActive(false);
            var factoryIdentity = factoryObject.AddComponent<Mirage.NetworkIdentity>();
            var building = factoryObject.AddComponent<Building>();
            var factory = factoryObject.AddComponent<Factory>();
            var faction = ScriptableObject.CreateInstance<Faction>();
            faction.factionName = "A19J isolated inventory test";
            hq.faction = faction;
            var player = Resources.FindObjectsOfTypeAll<Player>().First(x => x.isActiveAndEnabled && x.IsServer && x.Owner != null);
            var owned = player.OwnedAirframes.ToArray();
            float value = Variant.value;
            int rank = Variant.aircraftParameters.rankRequired;
            var previousMissionManager = MissionManager.i;
            GameObject missionObject = null;
            try
            {
                if (previousMissionManager == null)
                {
                    // The encyclopedia has no mission clock component, but the native
                    // Factory.Produce method records a production timestamp.
                    missionObject = new GameObject("A19J_Inventory_Test_Clock");
                    missionObject.SetActive(false);
                    missionObject.AddComponent<Mirage.NetworkIdentity>();
                    MissionManager.i = missionObject.AddComponent<MissionManager>();
                }
                AccessTools.Method(typeof(Mirage.NetworkIdentity), "SetServerValues").Invoke(hqIdentity, new object[] { manager.Server, manager.ServerObjectManager });
                AccessTools.Method(typeof(Mirage.NetworkIdentity), "SetServerValues").Invoke(factoryIdentity, new object[] { manager.Server, manager.ServerObjectManager });
                Set(hqIdentity, "<NetId>k__BackingField", 0x41313901u);
                Set(factoryIdentity, "<NetId>k__BackingField", 0x41313902u);
                building.NetworkHQ = hq;
                Set(factory, "attachedUnit", building);
                var settings = new NuclearOption.SavedMission.MissionFaction(faction.factionName);
                settings.supplies.Add(new NuclearOption.SavedMission.UnitCount(Original.jsonKey, 99));
                var mission = new NuclearOption.SavedMission.Mission();
                mission.factions.Add(settings);
                // Other installed mods assume a complete playable campaign in their
                // OnMissionLoad postfixes. Use the original native loader only for
                // this inactive fixture and apply our two hooks around it explicitly.
                // No third-party patches are removed or changed.
                harmony.CreateReversePatcher(AccessTools.Method(typeof(FactionHQ), "OnMissionLoad"),
                    new HarmonyMethod(typeof(A19JPlugin), nameof(LoadNativeFactionFixture))).Patch(HarmonyReversePatchType.Original);
                var loadPatches = Harmony.GetPatchInfo(AccessTools.Method(typeof(FactionHQ), "OnMissionLoad"));
                if (!loadPatches.Prefixes.Any(x => x.owner == Guid) || !loadPatches.Postfixes.Any(x => x.owner == Guid))
                    throw new InvalidOperationException("Faction inventory load hooks were not installed.");
                Action load = () => { BeginFactionLoad(hq, mission); LoadNativeFactionFixture(hq, mission); FactionLoaded(hq); };
                Action<UnitDefinition> produce = definition =>
                {
                    Set(factory, "productionUnit", definition);
                    Set(factory, "factoryType", Factory.FactoryType.Aircraft);
                    Set(factory, "isProducing", true);
                    Set(factory, "productionInterval", 1f);
                    Set(factory, "cumulatedProduction", 0f);
                    AccessTools.Method(typeof(Factory), "Produce").Invoke(factory, null);
                };
                Action<int, int> expect = (original, variant) =>
                {
                    if (hq.GetUnitSupply(Original) != original || hq.GetUnitSupply(Variant) != variant)
                        throw new InvalidOperationException("Inventory mismatch; expected A-19/A-19J " + original + "/" + variant
                            + ", got " + hq.GetUnitSupply(Original) + "/" + hq.GetUnitSupply(Variant));
                };
                load(); expect(99, 99);
                Logger.LogInfo("A19J inventory check: native faction supply reports 99 A-19J airframes.");
                if (!hq.AircraftSupply.ContainsKey(Variant)) throw new InvalidOperationException("A-19J has no real faction inventory entry.");
                // Some loaders create zero placeholders for every registered aircraft.
                // They must not be mistaken for an authored zero in the mission file.
                BeginFactionLoad(hq, mission); LoadNativeFactionFixture(hq, mission);
                hq.AircraftSupply[Variant] = new FactionHQ.RuntimeSupply(0);
                FactionLoaded(hq); expect(99, 99);
                BeginFactionLoad(hq, mission); LoadNativeFactionFixture(hq, mission);
                expect(99, 99); // A first UI read must repair a deferred host setup.
                hq.ModifyUnitSupply(Variant, -1); expect(98, 98);
                hq.ModifyUnitSupply(Original, -1); expect(97, 97);
                produce(Original); expect(98, 98);
                produce(Variant); expect(99, 99);
                hq.ModifyUnitSupply(Original, -99); expect(0, 0);
                // Exercise the stock game's queue filter and rank path with explicit
                // temporary test values, then restore the released aircraft settings.
                Variant.value = float.MaxValue / 4f;
                Variant.aircraftParameters.rankRequired = 0;
                if (player.OwnsAirframe(Variant, true)) throw new InvalidOperationException("Test player already owns A-19J.");
                hq.RequestReservedAirframe(player, Variant);
                var requests = Get<IDictionary>(hq, "reserveRequests");
                if (!requests.Contains(player)) throw new InvalidOperationException("Native reservation did not queue.");
                produce(Original); expect(0, 0);
                if (player.OwnedAirframeTypeCount(Variant, true) != 1 || requests.Contains(player))
                    throw new InvalidOperationException("Factory refill did not grant exactly one queued A-19J and clear its request.");
                Variant.value = value;
                Variant.aircraftParameters.rankRequired = rank;
                settings.supplies.Add(new NuclearOption.SavedMission.UnitCount(AircraftKey, 7));
                load(); expect(99, 7);
                hq.ModifyUnitSupply(Variant, -1); expect(99, 6);
                produce(Original); expect(100, 6);
                produce(Variant); expect(100, 7);
                settings.supplies.Last().Count = 0;
                load(); expect(99, 0);
                produce(Original); expect(100, 0);
                settings.supplies.Clear();
                load(); expect(0, 0);
                produce(Original); expect(1, 1);
                settings.supplies.Add(new NuclearOption.SavedMission.UnitCount(Original.jsonKey, 99));
                settings.restrictions = new NuclearOption.SavedMission.Restrictions
                { aircraft = new List<string> { Original.jsonKey } };
                load(); expect(99, 99);
                if (!hq.restrictedAircraft.Contains(AircraftKey)) throw new InvalidOperationException("A-19 faction restriction was not inherited.");
                SessionStopped();
                if (hq.AircraftSupply.ContainsKey(Variant) || hq.GetUnitSupply(Original) != 99)
                    throw new InvalidOperationException("Session cleanup did not remove only the shared inventory entry.");
                NetworkConfigured(SocketType.Offline);
                Logger.LogInfo("A19J INVENTORY VALIDATION PASSED: real 99 stock, shared consumption, native A-19/A-19J factory production, depleted supply, queued A-19J refill, explicit stock and zero preserved, faction restrictions inherited, online cleanup.");
            }
            finally
            {
                Variant.value = value;
                Variant.aircraftParameters.rankRequired = rank;
                player.OwnedAirframes.Clear();
                foreach (var airframe in owned) player.OwnedAirframes.Add(airframe);
                FactionLoading(hq);
                Set(hqIdentity, "<NetId>k__BackingField", 0u);
                Set(factoryIdentity, "<NetId>k__BackingField", 0u);
                Object.DestroyImmediate(factoryObject);
                Object.DestroyImmediate(hqObject);
                Object.DestroyImmediate(faction);
                MissionManager.i = previousMissionManager;
                if (missionObject != null) Object.DestroyImmediate(missionObject);
                NetworkConfigured(SocketType.Offline);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void LoadNativeFactionFixture(FactionHQ hq, NuclearOption.SavedMission.Mission mission)
        {
            throw new InvalidOperationException("The explicit validation fixture has not installed its reverse patch.");
        }

        private IEnumerator ValidationMode()
        {
            float deadline = Time.realtimeSinceStartup + 180f;
            while (Variant == null && Time.realtimeSinceStartup < deadline) yield return null;
            int exitCode = 1;
            try
            {
                if (Variant == null) throw new InvalidOperationException("A-19J did not finish registration.");
                ValidateNetworkRegistration();
                NetworkConfigured(SocketType.Offline);
                ValidatePrefab(Variant);
                var prefab = Variant.unitPrefab;
                if (prefab.activeInHierarchy) throw new InvalidOperationException("Stored aircraft prefab unexpectedly active.");
                if (prefab.GetComponentsInChildren<UnitPart>(true).Length != Original.unitPrefab.GetComponentsInChildren<UnitPart>(true).Length)
                    throw new InvalidOperationException("The conversion changed the airframe damage-part count.");
                var compass = Encyclopedia.i.aircraft.Single(x => x.jsonKey == "trainer");
                var seen = new HashSet<object>();
                foreach (var component in prefab.GetComponentsInChildren<Component>(true))
                {
                    if (component == null) throw new InvalidOperationException("Missing script on A-19J.");
                    if (component.GetType().Assembly != typeof(Aircraft).Assembly) continue;
                    foreach (var field in component.GetType().GetFields(Fields))
                        if (!field.IsStatic && !field.IsNotSerialized && (field.IsPublic || field.IsDefined(typeof(SerializeField), true)))
                            CheckForeignReference(field.GetValue(component), Original.unitPrefab.transform, compass.unitPrefab.transform, seen, 0);
                }
                foreach (var source in Get<GameObject[]>(prefab.GetComponent<PowerSupply>(), "powerSources"))
                    if (source == null || source.GetComponent<IEngine>() == null)
                        throw new InvalidOperationException("Electrical power source is not connected to a jet.");
                if (Encyclopedia.Lookup[AircraftKey] != Variant || !Encyclopedia.i.aircraft.Contains(Variant))
                    throw new InvalidOperationException("Definition was not indexed.");
                Logger.LogInfo("A19J RUNTIME VALIDATION PASSED: registration, clone isolation, original damage parts, electrical power, nozzle references, no afterburners.");
                exitCode = 0;
            }
            catch (Exception ex) { Logger.LogError("A19J RUNTIME VALIDATION FAILED: " + ex); }
            SessionStopped();
            string multiplayerTest = Environment.GetEnvironmentVariable("A19J_VALIDATE_MULTIPLAYER");
            if (exitCode == 0 && !string.IsNullOrEmpty(multiplayerTest))
            {
                yield return Cysharp.Threading.Tasks.UniTask.ToCoroutine(async () =>
                {
                    try { await MultiplayerValidation(multiplayerTest); }
                    catch (Exception ex) { SpawnValidationError(ex.ToString()); }
                });
                if (spawnValidationFailed) exitCode = 1;
            }
            else if (exitCode == 0 && Environment.GetEnvironmentVariable("A19J_VALIDATE_SPAWN") == "1")
            {
                yield return SpawnValidationMode();
                if (spawnValidationFailed) exitCode = 1;
            }
            // BepInEx buffers disk logging. Leave time for the final measurements
            // to flush before this test-only process exits.
            Debug.Log("A19J VALIDATION EXIT CODE: " + exitCode);
            yield return new WaitForSecondsRealtime(3f);
            Application.Quit(exitCode);
        }

        private IEnumerator SpawnValidationMode()
        {
            float deadline = Time.realtimeSinceStartup + 120f;
            MainMenu menu = null;
            while (Time.realtimeSinceStartup < deadline)
            {
                menu = Resources.FindObjectsOfTypeAll<MainMenu>().FirstOrDefault(x => x.isActiveAndEnabled);
                if (menu != null) break;
                yield return null;
            }
            if (menu == null) { SpawnValidationError("Main menu was not ready."); yield break; }
            // In headless mode the visual loading-overlay completion can stall
            // MainMenu.State. Give the active scene time to finish loading instead.
            yield return new WaitForSecondsRealtime(5f);
            try
            {
                // This is the stock encyclopedia action: SocketType.Offline,
                // GameState.Encyclopedia. No lobby or remote socket is created.
                Logger.LogInfo("A19J spawn validation: opening the offline encyclopedia.");
                menu.SelectEncyclopedia();
            }
            catch (Exception ex) { SpawnValidationError(ex.ToString()); }
            if (spawnValidationFailed) yield break;
            EncyclopediaBrowser browser = null;
            deadline = Time.realtimeSinceStartup + 120f;
            while (Time.realtimeSinceStartup < deadline)
            {
                browser = Resources.FindObjectsOfTypeAll<EncyclopediaBrowser>().FirstOrDefault(x => x.isActiveAndEnabled && Get<bool>(x, "initialized"));
                if (browser != null) break;
                yield return null;
            }
            if (browser == null) { SpawnValidationError("Offline encyclopedia did not initialize."); yield break; }
            yield return new WaitForSecondsRealtime(2f);
            try
            {
                if (!IsOfflineSession()) throw new InvalidOperationException("Stock offline host was not recognised.");
                ValidateFactionInventory();
                Aircraft spawnResult = null;
                if (!GuardAircraftSpawn(Variant.unitPrefab, ref spawnResult))
                    throw new InvalidOperationException("Active server could not spawn A-19J.");
                Logger.LogInfo("A19J SERVER SPAWN GUARD PASSED: active native server accepted.");
            }
            catch (Exception ex) { SpawnValidationError(ex.ToString()); }
            if (spawnValidationFailed) yield break;
            try { AccessTools.Method(typeof(EncyclopediaBrowser), "RemoveUnit").Invoke(browser, null); }
            catch (Exception ex) { SpawnValidationError(ex.ToString()); }
            if (spawnValidationFailed) yield break;
            yield return null;
            try { AccessTools.Method(typeof(EncyclopediaBrowser), "SpawnAircraft").Invoke(browser, new object[] { Variant }); }
            catch (Exception ex) { SpawnValidationError(ex.ToString()); }
            if (spawnValidationFailed) yield break;
            yield return new WaitForSecondsRealtime(4f);
            try
            {
                var spawned = Get<GameObject>(browser, "spawnedUnitObject");
                if (spawned == null || !spawned.activeInHierarchy) throw new InvalidOperationException("A-19J did not spawn.");
                var aircraft = spawned.GetComponent<Aircraft>();
                if (aircraft == null || aircraft.definition != Variant) throw new InvalidOperationException("Spawned aircraft has the wrong definition.");
                if (aircraft.engineStates.Count != 2) throw new InvalidOperationException("Live aircraft did not initialize two engine states.");
                var liveJets = aircraft.engineStates.OfType<Turbojet>().ToArray();
                if (liveJets.Length != 2) throw new InvalidOperationException("Live engine states are not two Turbojets.");
                foreach (var jet in liveJets)
                {
                    if (Get<ControlInputs>(jet, "controlInputs") == null) throw new InvalidOperationException("Jet controls were not initialized.");
                    var nozzles = Get<JetNozzle[]>(jet, "nozzles");
                    if (nozzles.Length != 1) throw new InvalidOperationException("Live jet has the wrong nozzle count.");
                    foreach (var nozzle in nozzles)
                    {
                        var part = Get<UnitPart>(nozzle, "part");
                        if (part == null || part.parentUnit != aircraft || part.rb == null)
                            throw new InvalidOperationException("Nozzle did not initialize on the live aircraft physics part.");
                    }
                }
                Logger.LogInfo("A19J SPAWN VALIDATION PASSED: live offline encyclopedia aircraft, two initialized jet controls/states, attached nozzle physics and original airframe.");
            }
            catch (Exception ex) { SpawnValidationError(ex.ToString()); }
            if (!spawnValidationFailed)
                yield return RunupValidationMode(Get<GameObject>(browser, "spawnedUnitObject").GetComponent<Aircraft>());
        }

        private IEnumerator RunupValidationMode(Aircraft aircraft)
        {
            // Test-only restrained run-up in the offline encyclopedia. Normal
            // gameplay never enters this coroutine or changes these controls.
            var jets = aircraft.engineStates.OfType<Turbojet>().ToArray();
            float fuelBefore = 0f;
            try
            {
                if (jets.Length != 2) throw new InvalidOperationException("Run-up requires exactly two live jets.");
                ValidateLiveAudio(aircraft);
                var bodies = Get<List<UnitPart>>(aircraft, "partLookup").Where(x => x != null && x.rb != null).Select(x => x.rb).Distinct().ToArray();
                if (bodies.Length == 0) throw new InvalidOperationException("Run-up has no live rigidbodies to restrain.");
                foreach (var body in bodies)
                    body.constraints = RigidbodyConstraints.FreezeAll;
                // Refuel takes a fill ratio, not a mass in kilograms.
                foreach (var tank in aircraft.GetFuelTanks()) tank.Refuel(1f);
                fuelBefore = aircraft.GetFuelQuantity();
                if (fuelBefore <= 0f) throw new InvalidOperationException("Run-up test has no fuel.");
                foreach (var jet in jets)
                    foreach (var nozzle in Get<JetNozzle[]>(jet, "nozzles"))
                        if (Vector3.Dot(Get<Transform>(nozzle, "thrustTransform").forward, aircraft.transform.forward) < 0.99f)
                            throw new InvalidOperationException("Jet thrust is not aligned with the aircraft's forward axis.");
                Time.timeScale = 1f;
                Logger.LogInfo("A19J run-up validation: restrained offline engine start, full throttle for 20 seconds.");
            }
            catch (Exception ex) { SpawnValidationError(ex.ToString()); }
            if (spawnValidationFailed) yield break;
            float deadline = Time.realtimeSinceStartup + 20f;
            while (Time.realtimeSinceStartup < deadline)
            {
                aircraft.NetworkIgnition = true;
                foreach (var jet in jets) Get<ControlInputs>(jet, "controlInputs").throttle = 1f;
                yield return null;
            }
            try
            {
                foreach (var jet in jets)
                {
                    // JetNozzle.GetTotalThrust() reports afterburner additions
                    // only. Read actual dry engine thrust and force sent to its nozzle.
                    float delivered = jet.GetThrust();
                    float nozzleForce = Get<JetNozzle[]>(jet, "nozzles").Sum(x => Get<float>(x, "totalThrust"));
                    // Native jets reduce available RPM/thrust with air density;
                    // the multiplayer fixture is restrained at 2,000 m altitude.
                    if (float.IsNaN(delivered) || delivered < 20000f || jet.GetRPMRatio() < 0.60f)
                        throw new InvalidOperationException("Jet did not reach normal thrust/RPM: " + jet.name + ", thrust=" + delivered + ", RPM ratio=" + jet.GetRPMRatio());
                    if (Mathf.Abs(nozzleForce - delivered) > 10f)
                        throw new InvalidOperationException("Jet thrust did not reach its nozzle: " + jet.name + ", nozzle force=" + nozzleForce);
                    Logger.LogInfo("A19J run-up result: " + jet.name + " = " + delivered.ToString("F0") + " N, RPM ratio " + jet.GetRPMRatio().ToString("F3"));
                }
                float consumed = fuelBefore - aircraft.GetFuelQuantity();
                if (consumed <= 1f || consumed > 50f || float.IsNaN(consumed))
                    throw new InvalidOperationException("Run-up fuel draw was outside the expected range: " + consumed);
                Logger.LogInfo("A19J RUN-UP VALIDATION PASSED: two forward-facing jets spooled up and drew " + consumed.ToString("F2") + " kg of fuel. Restrained test, not a flight-handling test.");
            }
            catch (Exception ex) { SpawnValidationError(ex.ToString()); }
            aircraft.NetworkIgnition = false;
            foreach (var jet in jets) Get<ControlInputs>(jet, "controlInputs").throttle = 0f;
        }

        private void SpawnValidationError(string error)
        {
            spawnValidationFailed = true;
            Logger.LogError("A19J SPAWN VALIDATION FAILED: " + error);
            Debug.LogError("A19J SPAWN VALIDATION FAILED: " + error);
        }

        private static void CheckForeignReference(object value, Transform original, Transform compass, HashSet<object> seen, int depth)
        {
            if (value == null || depth > 16) return;
            Transform transform = value is Component component ? component.transform : value is GameObject go ? go.transform : null;
            if (transform != null)
            {
                if (transform.IsChildOf(original) || transform.IsChildOf(compass))
                    throw new InvalidOperationException("Foreign aircraft reference: " + transform.name);
                return;
            }
            if (value is Object || value is string || value is Delegate || value.GetType().IsPrimitive || value.GetType().IsEnum) return;
            if (!value.GetType().IsValueType && !seen.Add(value)) return;
            if (value is IEnumerable values)
            {
                foreach (var item in values) CheckForeignReference(item, original, compass, seen, depth + 1);
                return;
            }
            if (!value.GetType().IsSerializable) return;
            foreach (var field in value.GetType().GetFields(Fields))
                if (!field.IsStatic && !field.IsNotSerialized && (field.IsPublic || field.IsDefined(typeof(SerializeField), true)))
                    CheckForeignReference(field.GetValue(value), original, compass, seen, depth + 1);
        }
    }
}

