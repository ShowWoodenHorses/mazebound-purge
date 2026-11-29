using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Purge.Application.Assets;
using UnityEngine;
using UnityEngine.AddressableAssets;

namespace Purge.Presentation.Visual
{
    /// <summary>Loads distinct prefab references together before their views are created.</summary>
    internal sealed class PrefabLoadBatch
    {
        private readonly Dictionary<object, int> _indices = new Dictionary<object, int>();
        private readonly List<AssetReference> _references = new List<AssetReference>();

        public int Add(AssetReference reference)
        {
            if (reference == null || !reference.RuntimeKeyIsValid())
                throw new AssetLoadException(reference?.AssetGUID ?? "<null>", null);

            var key = reference.RuntimeKey;
            if (_indices.TryGetValue(key, out var index)) return index;
            index = _references.Count;
            _indices.Add(key, index);
            _references.Add(reference);
            return index;
        }

        public UniTask<GameObject[]> LoadAsync(IAssetOwner owner, CancellationToken cancellation)
        {
            var loads = new UniTask<GameObject>[_references.Count];
            for (var i = 0; i < loads.Length; i++)
                loads[i] = owner.LoadAsync<GameObject>(_references[i], cancellation);
            return UniTask.WhenAll(loads);
        }
    }
}
