using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Purge.Application.Assets;
using Purge.Core.Common;
using Purge.Core.Definitions;
using Purge.Core.Level;
using Purge.Core.Visual;
using Purge.Gameplay.Drops;
using Purge.Gameplay.Level;
using Purge.Gameplay.Weapons;
using UnityEngine;

namespace Purge.Presentation.Visual
{
    /// <summary>
    /// The weapon in the player's hands (ТЗ §39: WeaponRuntime → WeaponView). On load, the held prefabs of the
    /// weapons lying in this level, of the drop pool's and of the base pistol are loaded (<see cref="WeaponVisualCatalog"/>, level asset owner) and instantiated
    /// hidden in the hands — nothing is loaded or created during play (and <see cref="LevelWarmup"/> draws them once). The active weapon is shown, the other slot hidden. A melee weapon sits rigidly in the
    /// right hand (<see cref="CharacterWeaponRig.MeleeSocket"/>); a gun is posed every frame after animation by
    /// <see cref="CharacterWeaponRig.PoseGun"/>: grip in the right palm, barrel where the clip points it, chest turned
    /// toward the facing, left hand on the gun's <see cref="WeaponModel.GripLeft"/>. Must be registered after <see cref="PlayerViewPresenter"/>
    /// (same load stage and late tick: the player is placed first).
    /// </summary>
    public sealed class PlayerWeaponPresenter : ILevelLoadStep, ILevelLateTickable, IViewWarmup, IDisposable
    {
        private readonly LevelData _level;
        private readonly PlayerViewPresenter _playerView;
        private readonly WeaponSystem _weapons;
        private readonly WeaponVisualCatalog _catalog;
        private readonly IAssetOwner _assets;
        private readonly Dictionary<WeaponDefinition, GameObject> _prefabs = new Dictionary<WeaponDefinition, GameObject>();
        private readonly Dictionary<WeaponDefinition, GameObject> _instances = new Dictionary<WeaponDefinition, GameObject>();
        private readonly List<WeaponDefinition> _wanted = new List<WeaponDefinition>();
        private readonly DropPool _drops;
        private readonly PlayerDefinition _player;
        private readonly LevelLaunchOptions _options;
        private readonly Application.Services.SharedDefinitionsService _shared;

        private CharacterWeaponRig _rig;
        private GameObject _shown;
        private WeaponModel _shownModel;
        private bool _shownIsGun;
        private Transform _shownGrip;
        private bool _subscribed;

        public PlayerWeaponPresenter(LevelData level, PlayerViewPresenter playerView, WeaponSystem weapons,
            WeaponVisualCatalog catalog, IAssetOwner assets, DropPool drops = null, PlayerDefinition player = null,
            LevelLaunchOptions options = null, Application.Services.SharedDefinitionsService shared = null)
        {
            _options = options;
            _shared = shared;
            _drops = drops;
            _player = player;
            _level = level;
            _playerView = playerView;
            _weapons = weapons;
            _catalog = catalog;
            _assets = assets;
        }

        public LevelLoadStage Stage => LevelLoadStage.SpawnPlayer;

        /// <summary>The weapon model now in the player's hands, or null.</summary>
        public GameObject Shown => _shown;

        /// <summary>Marks of the weapon model in hands (muzzle, tip), or null.</summary>
        public WeaponModel ShownModel => _shown != null ? _shownModel : null;

        public async UniTask ExecuteAsync(CancellationToken cancellation)
        {
            _rig = _playerView.View != null ? _playerView.View.GetComponentInChildren<CharacterWeaponRig>() : null;
            if (_rig == null || !_rig.IsValid)
            {
                GameLog.Warning(LogChannel.Visual, "The player prefab has no weapon rig: weapons are not shown in hands.");
                return;
            }

            _wanted.Clear();
            foreach (var pickup in _level.Weapons) _wanted.Add(pickup.Definition);
            _wanted.Add(_options?.SecondWeapon);
            _wanted.Add(_options?.StartWeapon); // the run's start weapon (stage 11б)
            for (var i = 0; i < 2; i++) _wanted.Add(_weapons.Get((WeaponSlot)i)?.Definition); // a continued run's
            if (_drops != null) _wanted.AddRange(_drops.Weapons);
            if (_player != null) _wanted.Add(_player.BaseWeapon);
            if (Debug.isDebugBuild && _shared?.Content != null)
                foreach (var item in _shared.Content.Items)
                    if (item is WeaponDefinition weapon) _wanted.Add(weapon);
            var batch = new PrefabLoadBatch();
            var views = new List<(WeaponDefinition Definition, int Prefab)>();
            foreach (var definition in _wanted)
            {
                if (definition == null || _prefabs.ContainsKey(definition)) continue;
                _prefabs.Add(definition, null);

                var visual = _catalog != null ? _catalog.Find(definition) : null;
                if (visual?.HeldPrefab == null || !visual.HeldPrefab.RuntimeKeyIsValid())
                {
                    GameLog.Warning(LogChannel.Visual, $"Weapon '{definition.Id}' has no held look.");
                    continue;
                }

                views.Add((definition, batch.Add(visual.HeldPrefab)));
            }

            var prefabs = await batch.LoadAsync(_assets, cancellation);
            cancellation.ThrowIfCancellationRequested();
            foreach (var (definition, prefab) in views)
                _prefabs[definition] = prefabs[prefab];

            foreach (var definition in _prefabs.Keys)
            {
                var instance = GetOrCreate(definition);
                if (instance != null) instance.SetActive(false);
            }

            _weapons.Changed += Refresh;
            _subscribed = true;
            Refresh();
        }

        public void LateTick(float deltaTime)
        {
            if (_rig == null || !_rig.IsValid) return;
            var gun = _shownIsGun && _shown != null ? _shown.transform : null;
            if (gun != null) gun.localPosition = Vector3.zero; // The recoil moved it last frame.
            var aim = gun != null && _shownModel?.AlignWithAim == true ? _playerView.WeaponAim : Vector3.zero;
            _rig.PoseGun(gun, _shownGrip, deltaTime, aim, _shownModel?.ShoulderMount == true);
        }

        /// <summary>A shot's spring recoil of the gun in hands and the chest (<see cref="CharacterWeaponRig.Kick"/>).</summary>
        public void Kick(float back, float angle, float body)
        {
            if (_rig != null && _rig.IsValid && _shownIsGun) _rig.Kick(back, angle, body);
        }

        public void CollectWarmup(List<GameObject> objects)
        {
            foreach (var instance in _instances.Values)
                if (instance != null)
                    objects.Add(instance);
        }

        public void Dispose()
        {
            if (_subscribed)
            {
                _weapons.Changed -= Refresh;
                _subscribed = false;
            }

            // The models are children of the player view, destroyed with it.
            _instances.Clear();
            _prefabs.Clear();
            _shown = null;
            _shownModel = null;
            _shownGrip = null;
        }

        private void Refresh()
        {
            var weapon = _weapons.Active;
            var next = weapon != null ? GetOrCreate(weapon.Definition) : null;
            if (next == _shown) return;

            if (_shown != null) _shown.SetActive(false);
            _shown = next;
            _shownIsGun = weapon != null && !weapon.Definition.IsMelee;
            _shownGrip = null;
            _shownModel = null;
            if (_shown == null) return;

            var model = _shown.GetComponent<WeaponModel>();
            _shownModel = model;
            _shownGrip = model != null ? model.GripLeft : null;

            _shown.SetActive(true);
            LateTick(0f);
        }

        private GameObject GetOrCreate(WeaponDefinition definition)
        {
            if (definition == null) return null;
            if (_instances.TryGetValue(definition, out var instance)) return instance;

            _prefabs.TryGetValue(definition, out var prefab);
            if (prefab == null)
            {
                _instances[definition] = null;
                return null;
            }

            var parent = !definition.IsMelee ? _rig.PalmRight : _rig.MeleeSocket;
            instance = UnityEngine.Object.Instantiate(prefab, parent, false);
            instance.name = "Weapon " + definition.Id;
            instance.transform.localPosition = Vector3.zero;
            var model = instance.GetComponent<WeaponModel>();
            instance.transform.localRotation = model != null ? model.GripRotation : Quaternion.identity;
            if (model != null) instance.transform.localScale *= model.HeldScale;
            _instances[definition] = instance;
            return instance;
        }
    }
}
