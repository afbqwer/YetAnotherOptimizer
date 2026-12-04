using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld.Planet;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Cuts the two costs in <c>WorldObjectsHolder.WorldObjectsHolderTick</c>: the per-tick list copy and
	/// the per-object <c>DoTick</c> call for world objects that have nothing to do.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla copies <c>worldObjects</c> into a static list every tick so a tick handler may add or remove
	/// objects safely. The copy is only needed when the list changed, so a snapshot is reused while
	/// <c>(List reference, List._version)</c> is unchanged; a mutation during a tick bumps the version and the
	/// next tick rebuilds, which keeps the exact vanilla iteration set.
	/// </para>
	/// <para>
	/// <c>WorldObject.DoTick</c> runs a profiler scope, a virtual <c>Tick</c>, the interval counter and the
	/// holder walk. For a world object whose type overrides neither <c>Tick</c> nor <c>TickInterval</c>,
	/// whose comps override neither comp phase, and which is not an <c>IThingHolder</c>, every one of those
	/// steps is a no-op except the serialized <c>tickDelta</c> counter, so the whole call is skipped. The
	/// base comp phase methods are verified empty and the base tick loops are verified to be pure comp
	/// loops before this is trusted.
	/// </para>
	/// <para>
	/// Skipping a call also skips any foreign Harmony patch on the skipped method, so every patch on the
	/// five targets is a conflict, except for the one overlap that skips the same work: GPP's empty
	/// comp-tick skip on <c>WorldObject.Tick</c> calls <c>CompTick</c> only on the comps that override
	/// it, which is a strict superset of what this cache skips, so the two can run together. The stamps
	/// are injected fields, so an object without a plan is simply a zeroed stamp and is rebuilt on first
	/// use.
	/// </para>
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherMethods.WorldObjectsHolderTick"/>
	/// <seealso cref="WorldObjectTickCompatibility"/>
	public static class WorldObjectTickCache
	{
		private const byte TickFlag = 1;

		private const byte IntervalFlag = 2;

		private const byte HolderFlag = 4;

		private const byte AllFlags = TickFlag | IntervalFlag | HolderFlag;

		private const byte CompTickFlag = 1;

		private const byte CompIntervalFlag = 2;

		private const byte AllCompFlags = CompTickFlag | CompIntervalFlag;

		private static readonly Type[] IntervalParameters = { typeof(int) };

		private static readonly Dictionary<Type, byte> TypeFlags = new Dictionary<Type, byte>(128);

		private static readonly Dictionary<Type, byte> CompFlags = new Dictionary<Type, byte>(128);

		/// <summary>Per-holder snapshot of the live world-object list.</summary>
		public struct HolderStamp
		{
			/// <summary>The live list the snapshot was copied from.</summary>
			public List<WorldObject> Source;

			/// <summary><c>List._version</c> of that list when the snapshot was taken.</summary>
			public int Version;

			/// <summary>The snapshot iterated by the replacement body.</summary>
			public List<WorldObject> Snapshot;
		}

		/// <summary>Per-object answer to "does <c>DoTick</c> have anything to do".</summary>
		public struct ObjectStamp
		{
			/// <summary>The comps list the answer was derived from.</summary>
			public List<WorldObjectComp> Source;

			/// <summary><c>List._version</c> of that list when the answer was derived.</summary>
			public int Version;

			/// <summary>False until the first answer is built, so an all-zero stamp is never trusted.</summary>
			public bool Built;

			/// <summary>True when <c>DoTick</c> must run for this object.</summary>
			public bool Active;
		}

		private static bool _probed;

		private static bool _probePassed;

		private static Dictionary<short, OpCode> _opCodes;

		private static HashSet<OpCode> _pureOpcodes;

		// The two vanilla lists are read through the publicized reference; only List<T>._version needs an
		// accessor, because Krafs.Publicizer does not cover System.Private.CoreLib.
		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		/// <summary>
		/// Proves every runtime path the skip depends on: both injected stamps, the two publicized lists,
		/// <c>List._version</c>, the empty comp phases and the two vanilla comp loops.
		/// </summary>
		internal static bool Resolve()
		{
			if (_probed)
				return _probePassed;
			_probed = true;

			try
			{
				var holder = (WorldObjectsHolder)RuntimeHelpers.GetUninitializedObject(typeof(WorldObjectsHolder));
				var objects = new List<WorldObject>();
				holder.worldObjects = objects;
				if (!ReferenceEquals(holder.worldObjects, objects))
					return false;

				var before = UVersion(objects);
				objects.Add(null);
				if (UVersion(objects) == before)
					return false;

				ref var holderStamp = ref PrepatcherFields.WorldObjectsSnapshot(holder);
				holderStamp.Source = objects;
				holderStamp.Version = before;
				if (!ReferenceEquals(holderStamp.Source, objects) || holderStamp.Version != before)
					return false;

				var worldObject = (WorldObject)RuntimeHelpers.GetUninitializedObject(typeof(WorldObject));
				var comps = new List<WorldObjectComp>();
				worldObject.comps = comps;
				if (!ReferenceEquals(worldObject.comps, comps))
					return false;

				ref var objectStamp = ref PrepatcherFields.WorldObjectTick(worldObject);
				objectStamp.Source = comps;
				objectStamp.Version = before;
				if (!ReferenceEquals(objectStamp.Source, comps) || objectStamp.Version != before)
					return false;

				_probePassed = BasePhasesAreEmpty() && BaseTickLoopsArePure();
			}
			catch (Exception)
			{
				_probePassed = false;
			}
			return _probePassed;
		}

		/// <summary>
		/// Replacement body for <c>WorldObjectsHolder.WorldObjectsHolderTick</c>. When the option is off the
		/// vanilla copy-and-tick is reproduced with the same temporary-list semantics.
		/// </summary>
		public static void TickHolder(WorldObjectsHolder holder)
		{
			if (WorldObjectTickGate.Active)
			{
				var source = holder.worldObjects;
				if (source != null)
				{
					ref var stamp = ref PrepatcherFields.WorldObjectsSnapshot(holder);
					var version = UVersion(source);
					if (!ReferenceEquals(stamp.Source, source) || stamp.Version != version ||
						stamp.Snapshot == null)
					{
						if (stamp.Snapshot == null)
							stamp.Snapshot = new List<WorldObject>(source.Count);
						stamp.Snapshot.Clear();
						stamp.Snapshot.AddRange(source);
						stamp.Source = source;
						stamp.Version = version;
					}

					var snapshot = stamp.Snapshot;
					for (var i = 0; i < snapshot.Count; i++)
					{
						var worldObject = snapshot[i];
						if (worldObject == null || NeedsTick(worldObject))
						{
							// A null entry reaches the same NullReferenceException as the vanilla loop.
							worldObject.DoTick();
						}
					}
					return;
				}
			}

			var objects = holder.worldObjects;
			if (objects == null)
				return;

			// The vanilla temporary list, so the fallback is byte-for-byte the original body.
			var scratch = WorldObjectsHolder.tmpWorldObjects;
			scratch.Clear();
			scratch.AddRange(objects);
			for (var i = 0; i < scratch.Count; i++)
				scratch[i].DoTick();
		}

		/// <summary>
		/// True when <c>DoTick</c> can do observable work for this object. The answer is rebuilt whenever
		/// the live comps list changes so a mod that edits it in place is noticed.
		/// </summary>
		private static bool NeedsTick(WorldObject worldObject)
		{
			var comps = worldObject.comps;
			ref var stamp = ref PrepatcherFields.WorldObjectTick(worldObject);
			var version = comps == null ? 0 : UVersion(comps);
			if (!stamp.Built || !ReferenceEquals(stamp.Source, comps) || stamp.Version != version)
			{
				stamp.Active = Compute(worldObject, comps);
				stamp.Source = comps;
				stamp.Version = version;
				stamp.Built = true;
			}
			return stamp.Active;
		}

		private static bool Compute(WorldObject worldObject, List<WorldObjectComp> comps)
		{
			if ((TypeFlagsOf(worldObject.GetType()) & AllFlags) != 0)
				return true;

			if (comps != null)
			{
				for (var i = 0; i < comps.Count; i++)
				{
					var comp = comps[i];
					if (comp == null || CompFlagsOf(comp.GetType()) != 0)
						return true;
				}
			}
			return false;
		}

		private static byte TypeFlagsOf(Type type)
		{
			byte flags;
			if (TypeFlags.TryGetValue(type, out flags))
				return flags;

			try
			{
				flags = 0;
				if (OverridesWorldObjectMethod(type, "Tick", null))
					flags |= TickFlag;
				if (OverridesWorldObjectMethod(type, "TickInterval", IntervalParameters))
					flags |= IntervalFlag;
				if (typeof(IThingHolder).IsAssignableFrom(type))
					flags |= HolderFlag;
			}
			catch (Exception)
			{
				flags = AllFlags;
			}

			TypeFlags[type] = flags;
			return flags;
		}

		private static byte CompFlagsOf(Type type)
		{
			byte flags;
			if (CompFlags.TryGetValue(type, out flags))
				return flags;

			try
			{
				flags = 0;
				if (OverridesCompMethod(type, nameof(WorldObjectComp.CompTick), null))
					flags |= CompTickFlag;
				if (OverridesCompMethod(type, nameof(WorldObjectComp.CompTickInterval), IntervalParameters))
					flags |= CompIntervalFlag;
			}
			catch (Exception)
			{
				flags = AllCompFlags;
			}

			CompFlags[type] = flags;
			return flags;
		}

		/// <summary>
		/// True when the type declares its own method. An uninspectable type is treated as overriding, which
		/// keeps the vanilla <c>DoTick</c> call.
		/// </summary>
		private static bool OverridesWorldObjectMethod(Type type, string name, Type[] parameters)
		{
			var method = type.GetMethod(name,
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
				parameters ?? Type.EmptyTypes, null);
			return method == null || method.DeclaringType != typeof(WorldObject);
		}

		private static bool OverridesCompMethod(Type type, string name, Type[] parameters)
		{
			var method = type.GetMethod(name,
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
				parameters ?? Type.EmptyTypes, null);
			return method == null || method.DeclaringType != typeof(WorldObjectComp);
		}

		private static bool BasePhasesAreEmpty()
		{
			return IsBodyEmpty(AccessTools.Method(typeof(WorldObjectComp), nameof(WorldObjectComp.CompTick))) &&
				IsBodyEmpty(AccessTools.Method(typeof(WorldObjectComp),
					nameof(WorldObjectComp.CompTickInterval), IntervalParameters));
		}

		private static bool BaseTickLoopsArePure()
		{
			return CompLoopVerifiable(AccessTools.Method(typeof(WorldObject), "Tick"),
					nameof(WorldObjectComp.CompTick)) &&
				CompLoopVerifiable(AccessTools.Method(typeof(WorldObject), "TickInterval", IntervalParameters),
					nameof(WorldObjectComp.CompTickInterval));
		}

		/// <summary>
		/// True when a base tick body still proves the skip: it is the vanilla comps loop, or GPP's
		/// empty comp-tick skip owns it.
		/// </summary>
		/// <remarks>
		/// Any Harmony patch wraps the body in a call stub, so <see cref="IsPureCompLoop"/> cannot read
		/// the loop afterwards. For <c>Tick</c> that is expected with GPP installed: its prefix calls
		/// <c>CompTick</c> only on the comps that override it and returns false, which is the same walk
		/// this cache assumes for every object it does not skip. The other patch kinds are still
		/// enumerated by <see cref="FindConflict"/>, so a transpiler or a postfix from anyone else is
		/// reported there instead of being mistaken for the whitelisted body.
		/// </remarks>
		private static bool CompLoopVerifiable(MethodBase method, string compMethodName)
		{
			return IsPureCompLoop(method, compMethodName) ||
				GppCompatibility.SkipsEmptyWorldObjectCompTick(method);
		}

		private static bool IsBodyEmpty(MethodBase method)
		{
			var il = method?.GetMethodBody()?.GetILAsByteArray();
			if (il == null || il.Length == 0)
				return false;

			var sawRet = false;
			for (var i = 0; i < il.Length; i++)
			{
				if (il[i] == OpCodes.Ret.Value)
				{
					sawRet = true;
					continue;
				}
				if (il[i] != OpCodes.Nop.Value)
					return false;
			}
			return sawRet;
		}

		/// <summary>
		/// Validates that a base tick body is the unchanged comps loop: it may load only the <c>comps</c>
		/// field, call only <c>List&lt;WorldObjectComp&gt;</c>'s count/indexer and the expected comp phase,
		/// and otherwise contain only side-effect-free stack and branch instructions.
		/// </summary>
		private static bool IsPureCompLoop(MethodBase method, string compMethodName)
		{
			var module = method?.Module;
			var il = method?.GetMethodBody()?.GetILAsByteArray();
			if (module == null || il == null || il.Length == 0)
				return false;

			var sawComps = false;
			var sawCompCall = false;
			var index = 0;
			while (index < il.Length)
			{
				OpCode opCode;
				if (!TryReadOpCode(il, ref index, out opCode))
					return false;

				int size;
				if (!TryGetOperandSize(opCode, il, index, out size))
					return false;
				var operand = index;
				if (operand + size > il.Length)
					return false;
				index += size;

				switch (opCode.OperandType)
				{
					case OperandType.InlineField:
						var field = ResolveField(module, ReadInt32(il, operand));
						if (field == null || field.Name != "comps" ||
							field.DeclaringType != typeof(WorldObject))
							return false;
						sawComps = true;
						break;

					case OperandType.InlineMethod:
						var called = ResolveMethod(module, ReadInt32(il, operand));
						if (called == null)
							return false;
						if (called.Name == compMethodName &&
							called.DeclaringType == typeof(WorldObjectComp))
						{
							sawCompCall = true;
						}
						else if (!IsWorldObjectCompList(called.DeclaringType) ||
								 (called.Name != "get_Count" && called.Name != "get_Item"))
						{
							return false;
						}
						break;

					default:
						if (!PureOpcodes.Contains(opCode))
							return false;
						break;
				}
			}

			return sawComps && sawCompCall;
		}

		/// <summary>
		/// True for <c>List&lt;WorldObjectComp&gt;</c> whether the resolved reference keeps the constructed
		/// type or only its generic definition.
		/// </summary>
		private static bool IsWorldObjectCompList(Type type)
		{
			if (type == typeof(List<WorldObjectComp>))
				return true;
			if (type == null || !type.IsGenericType || type.GetGenericTypeDefinition() != typeof(List<>))
				return false;

			var arguments = type.GetGenericArguments();
			return arguments.Length == 1 && arguments[0] == typeof(WorldObjectComp);
		}

		private static bool TryReadOpCode(byte[] il, ref int index, out OpCode opCode)
		{
			opCode = default;
			if (index >= il.Length)
				return false;

			var first = il[index++];
			short value;
			if (first == 0xFE)
			{
				if (index >= il.Length)
					return false;
				value = (short)(0xFE00 | il[index++]);
			}
			else
			{
				value = first;
			}

			return OpCodesByValue().TryGetValue(value, out opCode);
		}

		private static bool TryGetOperandSize(OpCode opCode, byte[] il, int index, out int size)
		{
			switch (opCode.OperandType)
			{
				case OperandType.InlineNone:
					size = 0;
					return true;
				case OperandType.ShortInlineI:
				case OperandType.ShortInlineBrTarget:
				case OperandType.ShortInlineVar:
					size = 1;
					return true;
				case OperandType.InlineVar:
					size = 2;
					return true;
				case OperandType.InlineI:
				case OperandType.InlineBrTarget:
				case OperandType.InlineField:
				case OperandType.InlineMethod:
				case OperandType.InlineSig:
				case OperandType.InlineString:
				case OperandType.InlineTok:
				case OperandType.InlineType:
				case OperandType.ShortInlineR:
					size = 4;
					return true;
				case OperandType.InlineI8:
				case OperandType.InlineR:
					size = 8;
					return true;
				case OperandType.InlineSwitch:
					if (index + 4 > il.Length)
					{
						size = 0;
						return false;
					}
					var count = BitConverter.ToInt32(il, index);
					if (count < 0 || count > (il.Length - index - 4) / 4)
					{
						size = 0;
						return false;
					}
					size = 4 + count * 4;
					return true;
				default:
					size = 0;
					return false;
			}
		}

		private static int ReadInt32(byte[] il, int index)
		{
			return BitConverter.ToInt32(il, index);
		}

		private static FieldInfo ResolveField(Module module, int token)
		{
			try
			{
				return module.ResolveField(token);
			}
			catch (Exception)
			{
				return null;
			}
		}

		private static MethodBase ResolveMethod(Module module, int token)
		{
			try
			{
				return module.ResolveMethod(token);
			}
			catch (Exception)
			{
				return null;
			}
		}

		private static Dictionary<short, OpCode> OpCodesByValue()
		{
			if (_opCodes != null)
				return _opCodes;

			var map = new Dictionary<short, OpCode>(256);
			var fields = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
			for (var i = 0; i < fields.Length; i++)
			{
				if (fields[i].FieldType != typeof(OpCode))
					continue;
				var opCode = (OpCode)fields[i].GetValue(null);
				map[(short)opCode.Value] = opCode;
			}
			_opCodes = map;
			return map;
		}

		private static HashSet<OpCode> PureOpcodes
		{
			get
			{
				if (_pureOpcodes != null)
					return _pureOpcodes;

				_pureOpcodes = new HashSet<OpCode>
				{
					OpCodes.Nop,
					OpCodes.Ret,
					OpCodes.Ldarg_0,
					OpCodes.Ldarg_1,
					OpCodes.Ldarg_2,
					OpCodes.Ldarg_3,
					OpCodes.Ldarg_S,
					OpCodes.Ldarg,
					OpCodes.Ldloc_0,
					OpCodes.Ldloc_1,
					OpCodes.Ldloc_2,
					OpCodes.Ldloc_3,
					OpCodes.Ldloc_S,
					OpCodes.Ldloc,
					OpCodes.Stloc_0,
					OpCodes.Stloc_1,
					OpCodes.Stloc_2,
					OpCodes.Stloc_3,
					OpCodes.Stloc_S,
					OpCodes.Stloc,
					OpCodes.Ldc_I4_M1,
					OpCodes.Ldc_I4_0,
					OpCodes.Ldc_I4_1,
					OpCodes.Ldc_I4_2,
					OpCodes.Ldc_I4_3,
					OpCodes.Ldc_I4_4,
					OpCodes.Ldc_I4_5,
					OpCodes.Ldc_I4_6,
					OpCodes.Ldc_I4_7,
					OpCodes.Ldc_I4_8,
					OpCodes.Ldc_I4_S,
					OpCodes.Ldc_I4,
					OpCodes.Add,
					OpCodes.Sub,
					OpCodes.Br_S,
					OpCodes.Br,
					OpCodes.Brtrue_S,
					OpCodes.Brtrue,
					OpCodes.Brfalse_S,
					OpCodes.Brfalse,
					OpCodes.Blt_S,
					OpCodes.Blt,
					OpCodes.Bge_S,
					OpCodes.Bge,
					OpCodes.Ble_S,
					OpCodes.Ble,
					OpCodes.Bgt_S,
					OpCodes.Bgt,
					OpCodes.Beq_S,
					OpCodes.Beq,
					OpCodes.Bne_Un_S,
					OpCodes.Bne_Un,
				};
				return _pureOpcodes;
			}
		}

		/// <summary>
		/// Returns every reason the skip must not run, or null when it may.
		/// </summary>
		internal static List<string> FindConflict()
		{
			var reasons = new List<string>(8);

			var holderTick = AccessTools.Method(typeof(WorldObjectsHolder),
				nameof(WorldObjectsHolder.WorldObjectsHolderTick));
			if (holderTick == null)
				reasons.Add("WorldObjectsHolder.WorldObjectsHolderTick is missing");
			else
			{
				// The holder body is replaced, so a foreign transpiler has nothing left to match. A
				// plain void prefix or postfix still runs around the replacement — GPP's tick probes
				// attach exactly that — while a boolean prefix that returns false takes the call over
				// and is reported by the compatibility pass with its own reason.
				PatchConflictGuard.CollectForeignConflicts(holderTick, includeAll: false, reasons);
			}

			var doTick = AccessTools.Method(typeof(WorldObject), nameof(WorldObject.DoTick));
			if (doTick == null)
				reasons.Add("WorldObject.DoTick is missing");
			else
			{
				// The whole call is skipped for inert objects, so every patch kind is lost there.
				PatchConflictGuard.CollectForeignConflicts(doTick, includeAll: true, reasons);
				PatchConflictGuard.CollectForeignFinalizers(doTick, reasons);
			}

			var tick = AccessTools.Method(typeof(WorldObject), "Tick");
			if (tick == null)
			{
				reasons.Add("WorldObject.Tick is missing");
			}
			else
			{
				if (!CompLoopVerifiable(tick, nameof(WorldObjectComp.CompTick)))
					reasons.Add("WorldObject.Tick is no longer a pure comp loop");
				PatchConflictGuard.CollectForeignConflicts(tick, includeAll: true, reasons,
					GppCompatibility.IsCompatibleWorldObjectTickPatch);
				PatchConflictGuard.CollectForeignFinalizers(tick, reasons);
			}

			var interval = AccessTools.Method(typeof(WorldObject), "TickInterval", IntervalParameters);
			if (interval == null)
			{
				reasons.Add("WorldObject.TickInterval is missing");
			}
			else
			{
				if (!CompLoopVerifiable(interval, nameof(WorldObjectComp.CompTickInterval)))
					reasons.Add("WorldObject.TickInterval is no longer a pure comp loop");
				PatchConflictGuard.CollectForeignConflicts(interval, includeAll: true, reasons);
				PatchConflictGuard.CollectForeignFinalizers(interval, reasons);
			}

			var compTick = AccessTools.Method(typeof(WorldObjectComp), nameof(WorldObjectComp.CompTick));
			if (compTick == null)
			{
				reasons.Add("WorldObjectComp.CompTick is missing");
			}
			else
			{
				if (!IsBodyEmpty(compTick))
					reasons.Add("WorldObjectComp.CompTick is no longer empty");
				PatchConflictGuard.CollectForeignConflicts(compTick, includeAll: true, reasons);
				PatchConflictGuard.CollectForeignFinalizers(compTick, reasons);
			}

			var compInterval = AccessTools.Method(typeof(WorldObjectComp),
				nameof(WorldObjectComp.CompTickInterval), IntervalParameters);
			if (compInterval == null)
			{
				reasons.Add("WorldObjectComp.CompTickInterval is missing");
			}
			else
			{
				if (!IsBodyEmpty(compInterval))
					reasons.Add("WorldObjectComp.CompTickInterval is no longer empty");
				PatchConflictGuard.CollectForeignConflicts(compInterval, includeAll: true, reasons);
				PatchConflictGuard.CollectForeignFinalizers(compInterval, reasons);
			}

			return reasons.Count == 0 ? null : reasons;
		}
	}
}
