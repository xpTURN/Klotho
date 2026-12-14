using System;
#if NETCOREAPP
using System.Collections;
#endif
using System.Collections.Generic;
#if NETCOREAPP
using System.ComponentModel;
#endif
using System.Linq;
using System.Reflection;
#if NETCOREAPP
using System.Runtime.Serialization;
#endif
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.ECS.Json
{
    public sealed class DataAssetContractResolver : DefaultContractResolver
    {
#if NETCOREAPP
        // The base resolver asks TypeDescriptor whether a type converts to a string, and TypeDescriptor's static
        // caches then hold that type for the life of the process. The Godot editor loads the game into a collectible
        // load context and unloads it on every C# build, which one held type is enough to prevent. A type the
        // question can matter for — it names its own converter or JSON container — still goes to the base resolver.
        protected override JsonContract CreateContract(Type objectType)
            => objectType.IsCollectible
                && !(Nullable.GetUnderlyingType(objectType) ?? objectType).IsEnum
                && !typeof(IEnumerable).IsAssignableFrom(objectType)
                && !typeof(ISerializable).IsAssignableFrom(objectType)
                && !objectType.IsDefined(typeof(TypeConverterAttribute), true)
                && !objectType.IsDefined(typeof(JsonContainerAttribute), true)
                ? CreateObjectContract(objectType)
                : base.CreateContract(objectType);
#endif

        protected override List<MemberInfo> GetSerializableMembers(Type objectType)
        {
            var members = base.GetSerializableMembers(objectType);

            if (!typeof(IDataAsset).IsAssignableFrom(objectType))
                return members;

            return members.Where(m =>
                m.Name == nameof(IDataAsset.AssetId) ||
                m.GetCustomAttribute<KlothoOrderAttribute>() != null
            ).ToList();
        }

        protected override JsonObjectContract CreateObjectContract(Type objectType)
        {
            var contract = base.CreateObjectContract(objectType);
            if (!typeof(IDataAsset).IsAssignableFrom(objectType))
                return contract;

            // Route deserialization through ctor(int assetId) so the generator-emitted
            // parameterless ctor (single-instance assets) cannot bypass AssetId (which is
            // now a readonly backing field — no setter). base.CreateObjectContract prefers
            // the parameterless ctor when present, leaving CreatorParameters empty — that
            // mismatches our ctor(int) invocation, so we set CreatorParameters explicitly.
            var ctorInt = objectType.GetConstructor(new[] { typeof(int) });
            if (ctorInt != null)
            {
                contract.OverrideCreator = args => ctorInt.Invoke(args);
                contract.CreatorParameters.Clear();
                contract.CreatorParameters.Add(new JsonProperty
                {
                    PropertyName = nameof(IDataAsset.AssetId),
                    PropertyType = typeof(int),
                    Required = Required.Always,
                });
            }
            return contract;
        }
    }
}
