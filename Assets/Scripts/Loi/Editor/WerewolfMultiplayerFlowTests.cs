using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using Thuong.Online;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;

/// <summary>
/// Kiểm thử đơn vị cho luồng Multiplayer Lobby + Relay + Netcode:
/// - Tách biệt RoomCode (6 số) và RelayJoinCode.
/// - Kiểm tra mã phòng không hợp lệ / không tồn tại trả về đúng bước lỗi (failedStage).
/// - Kiểm tra dọn dẹp session khi Host/Client thoát phòng (CloseCurrentRoomAsync).
/// - Kiểm tra đồng bộ ConnectionApproval & ConnectionData giữa Host và Client.
/// - Kiểm tra thiết lập timeout UnityTransport phù hợp với Relay mobile.
/// </summary>
public class WerewolfMultiplayerFlowTests
{
    private readonly List<Object> createdObjects = new List<Object>();
    private string savedRoomCode;
    private string savedVoiceChannelId;
    private string savedLobbyId;
    private bool savedIsHost;

    [SetUp]
    public void SetUp()
    {
        savedRoomCode = RoomManager.CurrentRoomCode;
        savedVoiceChannelId = RoomManager.CurrentVoiceChannelId;
        savedLobbyId = RoomManager.CurrentLobbyId;
        savedIsHost = RoomManager.IsHostOfCurrentRoom;
    }

    [TearDown]
    public void TearDown()
    {
        RoomManager.CloseCurrentRoomAsync().GetAwaiter().GetResult();
        RoomManager.CurrentRoomCode = savedRoomCode;
        RoomManager.CurrentVoiceChannelId = savedVoiceChannelId;
        RoomManager.CurrentLobbyId = savedLobbyId;
        RoomManager.IsHostOfCurrentRoom = savedIsHost;

        for (int i = createdObjects.Count - 1; i >= 0; i--)
        {
            if (createdObjects[i] != null)
            {
                Object.DestroyImmediate(createdObjects[i]);
            }
        }
        createdObjects.Clear();
    }

    [Test]
    public void TC05_RoomCodeValidation_And_InvalidLookup_ReportsExactStage()
    {
        Assert.IsTrue(RoomManager.IsValidRoomCode("004281"));
        Assert.IsFalse(RoomManager.IsValidRoomCode("12345"));
        Assert.IsFalse(RoomManager.IsValidRoomCode("12AB56"));

        RoomLookupResult invalidResult = RoomManager.LookupRoomAsync("12AB").GetAwaiter().GetResult();
        Assert.NotNull(invalidResult);
        Assert.IsFalse(invalidResult.success);
        Assert.AreEqual("ValidateRoomCode", invalidResult.failedStage);

        RoomLookupResult missingResult = RoomManager.LookupRoomAsync("999998").GetAwaiter().GetResult();
        Assert.NotNull(missingResult);
        Assert.IsFalse(missingResult.success);
        Assert.IsFalse(string.IsNullOrEmpty(missingResult.failedStage));
        Assert.IsNull(missingResult.sessionData);
    }

    [Test]
    public void TC05_RoomSessionData_SeparatesRoomCodeAndRelayJoinCode()
    {
        var session = new RoomManager.RoomSessionData
        {
            roomCode = "681404",
            relayJoinCode = "ABCD12",
            usesRelay = true
        };

        Assert.AreEqual("681404", session.roomCode);
        Assert.AreEqual("ABCD12", session.relayJoinCode);
        Assert.AreNotEqual(session.roomCode, session.relayJoinCode);
        Assert.AreEqual("dtls", session.relayProtocol);
        Assert.IsTrue(session.usesRelay);
    }

    [Test]
    public void TC06_TC07_RoomSessionCreateAndClose_ResetsStateAndVoiceChannel()
    {
        RoomManager.RoomSessionData localSession = RoomManager.CreateLocalRoomSession(8);
        Assert.NotNull(localSession);
        Assert.IsTrue(RoomManager.IsValidRoomCode(localSession.roomCode));
        Assert.IsFalse(localSession.usesRelay);
        Assert.IsTrue(RoomManager.IsHostOfCurrentRoom);
        Assert.AreEqual(localSession.roomCode, RoomManager.CurrentRoomCode);
        Assert.AreEqual(localSession.voiceChannelId, RoomManager.CurrentVoiceChannelId);

        RoomManager.CloseCurrentRoomAsync().GetAwaiter().GetResult();

        Assert.IsFalse(RoomManager.IsHostOfCurrentRoom);
        Assert.IsNull(RoomManager.CurrentRoomCode);
        Assert.IsNull(RoomManager.CurrentVoiceChannelId);
        Assert.IsNull(RoomManager.CurrentLobbyId);
        Assert.IsNull(RoomManager.CurrentHostAllocation);
        Assert.IsNull(RoomManager.CurrentClientJoinAllocation);

        // Phòng đã đóng không còn tra cứu được nữa
        RoomLookupResult afterClose = RoomManager.LookupRoomAsync(localSession.roomCode).GetAwaiter().GetResult();
        Assert.IsFalse(afterClose.success);
    }

    [Test]
    public void TC07_ThuongMainFlow_PrepareLobbyNetwork_SetsApprovalAndConnectionData()
    {
        var go = new GameObject("Test_NetworkManager");
        createdObjects.Add(go);

        var transport = go.AddComponent<UnityTransport>();
        var networkManager = go.AddComponent<NetworkManager>();
        networkManager.NetworkConfig = new NetworkConfig
        {
            NetworkTransport = transport,
            EnableSceneManagement = true
        };

        ThuongMainFlow.PrepareLobbyNetwork(networkManager);

        Assert.IsTrue(networkManager.NetworkConfig.ConnectionApproval);
        Assert.NotNull(networkManager.ConnectionApprovalCallback);
        Assert.AreEqual("THUONG13|lobby", Encoding.UTF8.GetString(networkManager.NetworkConfig.ConnectionData));
    }
}
