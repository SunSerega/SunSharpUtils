using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

using SunSharpUtils;
using SunSharpUtils.Ext.Bin;
using SunSharpUtils.Ext.Linq;

namespace Tests;

#nullable enable

file enum EBlockKind : Byte
{
	Invalid = 0,
	A,
	B,
	C,
}

file enum EBlockKind_v1 : Byte
{
	Invalid = 0,
	A,
	B,
	C,
}

internal partial class ExampleDataStash
{

	protected override Int32 CurrentTypedContentVersion => 2;
	protected override Int32 PreVersioningTypedContentVersion => 1;

	public Tests.ExampleDataStash.TypedContent.A AddA(Tests.ExampleDataStash.NetworkData.AddA network_data)
	{
		return this.UseNewWriteLocation(location =>
		{
			return location.AddNewBlock(
				hold_open: true, EBlockKind.A, add_parent_ref: false, TypedContent.ParseNetworkPacket(this, network_data),
				(content, common_info, file_data) => content.ReadBlock(common_info, file_data, is_new: true)
			);
		});
	}

	public Tests.ExampleDataStash.TypedContent.B AddB(Tests.ExampleDataStash.NetworkData.AddB network_data)
	{
		var parent = this.PendingCollectOne<Tests.ExampleDataStash.TypedContent.A>($"Looking for parent from network data {network_data}", (content, [MaybeNullWhen(false)] out result) => content.TryGetParent(network_data, out result));
		var location = parent.CommonInfo.Location;
		return location.AddNewBlock(
			hold_open: false, EBlockKind.B, add_parent_ref: true, TypedContent.ParseNetworkPacket(this, network_data),
			(content, common_info, file_data) => content.ReadBlock(common_info, parent, file_data, is_new: true)
		);
	}

	public Tests.ExampleDataStash.TypedContent.C AddC(Tests.ExampleDataStash.NetworkData.AddC network_data)
	{
		var parent = this.PendingCollectOne<Tests.ExampleDataStash.TypedContent.A?>($"Looking for parent from network data {network_data}", (content, [MaybeNullWhen(false)] out result) => content.TryGetParent(network_data, out result), on_not_found: () => null);
		if (parent is { })
		{
			var location = parent.CommonInfo.Location;
			return location.AddNewBlock(
				hold_open: false, EBlockKind.C, add_parent_ref: true, TypedContent.ParseNetworkPacket(this, network_data),
				(content, common_info, file_data) => content.ReadBlock(common_info, parent, file_data, is_new: true)
			);
		}
		else
		{
			return this.UseNewWriteLocation(location =>
			{
				return location.AddNewBlock(
					hold_open: false, EBlockKind.C, add_parent_ref: false, TypedContent.ParseNetworkPacket(this, network_data),
					(content, common_info, file_data) => content.ReadBlock(common_info, parent: null, file_data, is_new: true)
				);
			});
		}
	}

	public async Task CloseA(string key, CancellationToken cancel_token)
	{
		var model = this.PendingCollectOne<Tests.ExampleDataStash.TypedContent.A>($"Searching model A[{key}] for closing", (content, [MaybeNullWhen(false)] out result) => content.TryGetModelByKey(key, out result));
		if (!model.IsOpen)
		{
			Prompt.Notify($"{this}: Model {model} is already closed");
			return;
		}
		model.CommonInfo.Location.CloseBlock();
		model.IsOpen = false;
		await model.CloseContents(cancel_token);
	}

	public string[] SyncAllOpenA(string[] producer_side_keys)
	{
		var locally_open = this.PendingCollectAndOrganize<string, Tests.ExampleDataStash.TypedContent.A>((content, [MaybeNullWhen(false)] out result) => content.CollectAllOpenModels(out result), Tests.ExampleDataStash.TypedContent.GetModelKey);

		// Don't force close recently created models
		var max_force_close_record_time = DateTime.UtcNow.AddMinutes(-10);
		foreach (var key in locally_open.Keys.Except(producer_side_keys).ToArray())
		{
			var (file_id, model) = locally_open[key];
			if (model.CommonInfo.RecordTimeUtc > max_force_close_record_time)
				continue;
			// Doesn't matter if the model could not be closed, this method is only eventually consistent
			file_id.TryUsePendingContent(this, content =>
			{
				if (content.TryGetModelByKey(key, out Tests.ExampleDataStash.TypedContent.A? model) && model.IsOpen)
				{
					model.CommonInfo.Location.CloseBlock();
					model.IsOpen = false;
					Prompt.Notify($"{this}: Force closed {model}, because producer does not recognize it");
				}
			});
			locally_open.Remove(key);
		}

		return locally_open.Keys.ToArray();
	}

	public sealed partial class TypedContent
	{

		public void ApplyBlock(VersionInfo version, CommonTypedModelInfo common_info, ApplyBlockContext apply_block_context, ReadContext read_context, List<ITypedCloseableModel>? closable_models)
		{
			switch (version.TypedContentVersion)
			{
				case 2:
				{
					var command = read_context.ReadCommand<EBlockKind>();
					switch (command)
					{
						case EBlockKind.A:
						{
							var file_data = read_context.ReadFileData<Tests.ExampleDataStash.FileData.A>();
							var model = this.ReadBlock(common_info, file_data, is_new: false);
							closable_models?.Add(model);
							break;
						}
						case EBlockKind.B:
						{
							var parent_location = read_context.ReadParentLocation();
							if (!this.TryGetModelByLocation(parent_location, out A? parent))
								throw new InvalidOperationException($"{read_context.Description}: Parent A not found at {parent_location} when reading child B at {common_info.Location}");
							var file_data = read_context.ReadFileData<Tests.ExampleDataStash.FileData.B>();
							this.ReadBlock(common_info, parent, file_data, is_new: false);
							break;
						}
						case EBlockKind.C:
						{
							var parent_location = read_context.ReadParentLocation();
							if (!this.TryGetModelByLocation(parent_location, out A? parent))
								throw new InvalidOperationException($"{read_context.Description}: Parent A not found at {parent_location} when reading child C at {common_info.Location}");
							var file_data = read_context.ReadFileData<Tests.ExampleDataStash.FileData.C>();
							this.ReadBlock(common_info, parent, file_data, is_new: false);
							break;
						}
						default:
							throw new InvalidDataException($"{read_context.Description}: Invalid block kind for content version 2: {command}");
					}
					break;
				}
				case 1:
				{
					var command = read_context.ReadCommand<EBlockKind_v1>();
					switch (command)
					{
						case EBlockKind_v1.A:
						{
							var file_data = read_context.ReadFileData<Tests.ExampleDataStash.FileData.A>();
							var model = this.ReadBlock(common_info, file_data, is_new: false);
							closable_models?.Add(model);
							break;
						}
						case EBlockKind_v1.B:
						{
							var parent_location = read_context.ReadParentLocation();
							if (!this.TryGetModelByLocation(parent_location, out A? parent))
								throw new InvalidOperationException($"{read_context.Description}: Parent A not found at {parent_location} when reading child B at {common_info.Location}");
							var file_data = read_context.ReadFileData<Tests.ExampleDataStash.FileData_v1.B>();
							this.ReadBlockOldVersion(apply_block_context, common_info, parent, file_data);
							break;
						}
						case EBlockKind_v1.C:
						{
							var parent_location = read_context.ReadParentLocation();
							if (!this.TryGetModelByLocation(parent_location, out A? parent))
								throw new InvalidOperationException($"{read_context.Description}: Parent A not found at {parent_location} when reading child C at {common_info.Location}");
							var file_data = read_context.ReadFileData<Tests.ExampleDataStash.FileData.C>();
							this.ReadBlock(common_info, parent, file_data, is_new: false);
							break;
						}
						default:
							throw new InvalidDataException($"{read_context.Description}: Invalid block kind for content version 1: {command}");
					}
					break;
				}
				default:
					throw new InvalidDataException($"{read_context.Description}: Invalid content version: {version.TypedContentVersion}");
			}
		}

		public void CloseModel(BlockLocation location)
		{
			if (this.TryGetModelByLocation(location, out A? model_A))
			{
				model_A.IsOpen = false;
				return;
			}
			throw new InvalidOperationException($"No closable model found at {location}");
		}

		public void LogSealHeldByBlocks(String file_group_description, BlockLocation[] block_locations)
		{
			var old_model_list = block_locations.ToArray(GetModelByLocation);
			Prompt.Notify($"{old_model_list.Length} old_model_list are preventing sealing of {file_group_description}: {old_model_list.JoinToString("; ")}");

			Object GetModelByLocation(BlockLocation location)
			{
				if (this.TryGetModelByLocation(location, out A? model_A))
					return model_A;
				throw new InvalidOperationException($"No closable model found at {location}");
			}
		}

		public void Resave(ResaveContext context) => this.Resave(new TypedResaveContext(context, DateTime.MinValue));

		public sealed partial class A
		{
			public required CommonTypedModelInfo CommonInfo { get; init; }
			public Boolean IsOpen { get; set; } = true;
		}

		public sealed partial class B
		{
			public required CommonTypedModelInfo CommonInfo { get; init; }
			public required Tests.ExampleDataStash.TypedContent.A Parent { get; init; }
		}

		public sealed partial class C
		{
			public required CommonTypedModelInfo CommonInfo { get; init; }
			public required Tests.ExampleDataStash.TypedContent.A? Parent { get; init; }
		}

	}

	public sealed class TypedResaveContext(ResaveContext context, DateTime last_record_time_utc)
	{
		private readonly ResaveContext context = context;
		public DateTime last_record_time_utc = last_record_time_utc;

		public void AddBlock(Tests.ExampleDataStash.TypedContent.A model, Action<TypedResaveContext_A> resave_children)
		{
			if (model.CommonInfo.RecordTimeUtc < this.last_record_time_utc)
				throw new InvalidOperationException($"ExampleDataStash.TypedResaveContext: Cannot write A block with record time {model.CommonInfo.RecordTimeUtc} before last written record time {this.last_record_time_utc}");
			this.last_record_time_utc = model.CommonInfo.RecordTimeUtc;
			this.context.WriteBlock(model.CommonInfo, EBlockKind.A, parent_location: null, model.ConvertToFileData());
			resave_children.Invoke(new TypedResaveContext_A(this.context, this.last_record_time_utc));
		}

		public void AddBlock(Tests.ExampleDataStash.TypedContent.C model)
		{
			if (model.CommonInfo.RecordTimeUtc < this.last_record_time_utc)
				throw new InvalidOperationException($"ExampleDataStash.TypedResaveContext: Cannot write C block with record time {model.CommonInfo.RecordTimeUtc} before last written record time {this.last_record_time_utc}");
			this.last_record_time_utc = model.CommonInfo.RecordTimeUtc;
			this.context.WriteBlock(model.CommonInfo, EBlockKind.C, model.Parent?.CommonInfo.Location, model.ConvertToFileData());
		}

	}

	public sealed class TypedResaveContext_A(ResaveContext context, DateTime last_record_time_utc)
	{
		private readonly ResaveContext context = context;
		public DateTime last_record_time_utc = last_record_time_utc;

		public void AddBlock(Tests.ExampleDataStash.TypedContent.B model)
		{
			if (model.CommonInfo.RecordTimeUtc < this.last_record_time_utc)
				throw new InvalidOperationException($"ExampleDataStash.TypedResaveContext_A: Cannot write B block with record time {model.CommonInfo.RecordTimeUtc} before last written record time {this.last_record_time_utc}");
			this.last_record_time_utc = model.CommonInfo.RecordTimeUtc;
			this.context.WriteBlock(model.CommonInfo, EBlockKind.B, model.Parent?.CommonInfo.Location, model.ConvertToFileData());
		}

		public void AddBlock(Tests.ExampleDataStash.TypedContent.C model)
		{
			if (model.CommonInfo.RecordTimeUtc < this.last_record_time_utc)
				throw new InvalidOperationException($"ExampleDataStash.TypedResaveContext_A: Cannot write C block with record time {model.CommonInfo.RecordTimeUtc} before last written record time {this.last_record_time_utc}");
			this.last_record_time_utc = model.CommonInfo.RecordTimeUtc;
			this.context.WriteBlock(model.CommonInfo, EBlockKind.C, model.Parent?.CommonInfo.Location, model.ConvertToFileData());
		}

	}

}
