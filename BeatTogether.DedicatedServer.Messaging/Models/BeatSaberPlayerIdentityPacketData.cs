using BeatTogether.DedicatedServer.Messaging.Abstractions;
using BeatTogether.DedicatedServer.Messaging.Util;
using BeatTogether.DedicatedServer.Messaging.Enums;
using Krypton.Buffers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Text;
using System.Threading.Tasks;

namespace BeatTogether.DedicatedServer.Messaging.Models
{
	public sealed class BeatSaberPlayerIdentityPacketData : INetSerializable
	{
		public MultiplayerAvatarsData PlayerAvatar { get; set; } = new();
		public MultiplayerActiveHand ActiveHand { get; set; }

		public BeatSaberPlayerIdentityPacketData()
		{
		}

		public BeatSaberPlayerIdentityPacketData(MultiplayerAvatarsData playerAvatar, MultiplayerActiveHand activeHand)
		{
			PlayerAvatar = playerAvatar;
			ActiveHand = activeHand;
		}

		public void WriteTo(ref SpanBuffer writer)
		{
			PlayerAvatar.WriteTo(ref writer);
			writer.WriteUInt8((byte)ActiveHand);
		}

		public void ReadFrom(ref SpanBuffer reader)
		{
			PlayerAvatar.ReadFrom(ref reader);
			ActiveHand = (MultiplayerActiveHand)reader.ReadUInt8();
		}

	}
}
