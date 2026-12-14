using Google.Protobuf;
using Microsoft.Extensions.Options;
using NSpark.Exceptions;
using NSpark.Proto;
using NSpark.Services;
using NSpark.Signer;
using NSpark.UnitTests.TestSupport;

namespace NSpark.UnitTests.Services;

/// <summary>
/// The viewer key, as the reference SDK grants it: <c>update_wallet_setting</c> with the protocol's
/// <c>set_master_identity_public_key</c> or <c>clear_master_identity_public_key</c>, and the key a
/// viewer's mnemonic signs in as, derived with the same default account as a wallet.
/// </summary>
[TestFixture]
public class ViewerKeyTests
{
    private static WalletSetting Setting(SparkWallet wallet, bool privateEnabled, byte[]? viewer)
    {
        var setting = new WalletSetting
        {
            OwnerIdentityPublicKey = ByteString.CopyFrom(wallet.IdentityPublicKey),
            PrivateEnabled = privateEnabled,
        };
        if (viewer is not null)
        {
            setting.MasterIdentityPublicKey = ByteString.CopyFrom(viewer);
        }

        return setting;
    }

    private static string ValidViewerHex()
    {
        var keys = KeyDerivation.FromMnemonic(FakeOperator.Mnemonic, account: 5);
        return Convert.ToHexString(keys.IdentityKey.PrivateKey.PubKey.ToBytes()).ToLowerInvariant();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Granting_a_viewer_sends_its_key_and_returns_the_confirmed_settings(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        var viewerHex = ValidViewerHex();

        var settings = await FakeOperator.RunAsync(state, async wallet =>
        {
            state.Answer("update_wallet_setting", payload =>
            {
                var request = UpdateWalletSettingRequest.Parser.ParseFrom(payload);
                return new UpdateWalletSettingResponse
                {
                    WalletSetting = Setting(wallet, false, request.SetMasterIdentityPublicKey.ToByteArray()),
                };
            });
            return await wallet.SetViewerIdentityPublicKeyAsync(viewerHex.ToUpperInvariant(), ct);
        });

        settings.ViewerIdentityPublicKeyHex.Should().Be(viewerHex);
        settings.PrivateEnabled.Should().BeFalse();
#pragma warning disable CS0618 // The renamed property still answers.
        settings.MasterIdentityPublicKeyHex.Should().Be(viewerHex);
#pragma warning restore CS0618
        var sent = state.Answered("update_wallet_setting", UpdateWalletSettingRequest.Parser).Should().ContainSingle().Subject;
        sent.MasterIdentityPublicKeyUpdateCase.Should().Be(UpdateWalletSettingRequest.MasterIdentityPublicKeyUpdateOneofCase.SetMasterIdentityPublicKey);
        Convert.ToHexString(sent.SetMasterIdentityPublicKey.ToByteArray()).ToLowerInvariant().Should().Be(viewerHex);
        sent.HasPrivateEnabled.Should().BeFalse("granting a viewer leaves privacy as it is");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Revoking_the_viewer_sends_the_clear_flag(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        var settings = await FakeOperator.RunAsync(state, async wallet =>
        {
            state.Answer("update_wallet_setting", _ => new UpdateWalletSettingResponse { WalletSetting = Setting(wallet, true, null) });
            return await wallet.ClearViewerIdentityPublicKeyAsync(ct);
        });

        settings.ViewerIdentityPublicKeyHex.Should().BeNull();
        settings.PrivateEnabled.Should().BeTrue();
        var sent = state.Answered("update_wallet_setting", UpdateWalletSettingRequest.Parser).Single();
        sent.MasterIdentityPublicKeyUpdateCase.Should().Be(UpdateWalletSettingRequest.MasterIdentityPublicKeyUpdateOneofCase.ClearMasterIdentityPublicKey);
        sent.ClearMasterIdentityPublicKey.Should().BeTrue();
        sent.HasPrivateEnabled.Should().BeFalse();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Turning_privacy_on_sends_only_the_privacy_flag(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();

        await FakeOperator.RunAsync(state, async wallet =>
        {
            state.Answer("update_wallet_setting", _ => new UpdateWalletSettingResponse { WalletSetting = Setting(wallet, true, null) });
            await wallet.SetPrivacyEnabledAsync(true, ct);
        });

        var sent = state.Answered("update_wallet_setting", UpdateWalletSettingRequest.Parser).Single();
        sent.HasPrivateEnabled.Should().BeTrue();
        sent.PrivateEnabled.Should().BeTrue();
        sent.MasterIdentityPublicKeyUpdateCase.Should().Be(UpdateWalletSettingRequest.MasterIdentityPublicKeyUpdateOneofCase.None);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Settings_the_coordinator_leaves_out_are_refused(CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("query_wallet_setting", _ => new QueryWalletSettingResponse());

        var read = () => FakeOperator.RunAsync(state, wallet => wallet.GetWalletSettingsAsync(ct));

        await read.Should().ThrowAsync<SparkUntrustedResponseException>();
    }

    [TestCase("not hex", TestName = "A viewer key that is not hex is refused")]
    [TestCase("e0d4a6b9fbc42c9a1f2a3c4c1c3eaa9c2d8f00e8c71fd8a90b9c9e3a85e40a1b", TestName = "A 32-byte viewer key is refused")]
    [TestCase("05e0d4a6b9fbc42c9a1f2a3c4c1c3eaa9c2d8f00e8c71fd8a90b9c9e3a85e40a1b", TestName = "A viewer key with another prefix is refused")]
    [TestCase("02fffffffffffffffffffffffffffffffffffffffffffffffffffffffefffffc2f", TestName = "A viewer key off the curve is refused")]
    [CancelAfter(30_000)]
    public async Task A_malformed_viewer_key_is_refused_before_asking_the_operators(string viewerHex, CancellationToken ct)
    {
        var state = FakeOperatorState.Accepting();
        state.Answer("update_wallet_setting", _ => throw new AssertionException("The operators were asked."));

        var grant = () => FakeOperator.RunAsync(state, wallet => wallet.SetViewerIdentityPublicKeyAsync(viewerHex, ct));

        await grant.Should().ThrowAsync<ArgumentException>();
        state.Answered("update_wallet_setting", UpdateWalletSettingRequest.Parser).Should().BeEmpty();
    }

    [Test]
    public void An_uncompressed_viewer_key_is_refused()
    {
        var keys = KeyDerivation.FromMnemonic(FakeOperator.Mnemonic, account: 5);
        var uncompressed = Convert.ToHexString(keys.IdentityKey.PrivateKey.PubKey.Decompress().ToBytes());

        var parse = () => PublicKeys.ParseCompressedHex(uncompressed, "viewer");

        parse.Should().Throw<ArgumentException>();
        PublicKeys.ParseCompressedHex(ValidViewerHex(), "viewer").Should().HaveCount(33);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task The_derived_identity_key_is_the_one_the_mnemonics_wallet_signs_in_as(CancellationToken ct)
    {
        using var connection = FakeOperator.Connect(FakeOperatorState.Accepting());

        var byDefault = await connection.CreateWalletAsync(FakeOperator.Mnemonic, ct: ct);
        var third = await connection.CreateWalletAsync(FakeOperator.Mnemonic, account: 3, ct: ct);

        connection.DeriveIdentityPublicKeyHex(FakeOperator.Mnemonic).Should().Be(byDefault.IdentityPublicKeyHex);
        connection.DeriveIdentityPublicKeyHex(FakeOperator.Mnemonic, account: 3).Should().Be(third.IdentityPublicKeyHex);
        connection.DeriveIdentityPublicKeyHex(FakeOperator.Mnemonic, account: 3, passphrase: "x")
            .Should().NotBe(third.IdentityPublicKeyHex);
    }

    [Test]
    public void The_derived_identity_key_uses_account_1_on_mainnet_and_0_on_regtest()
    {
        using var mainnet = new SparkConnection(
            Options.Create(new SparkOptions { Network = SparkNetwork.Mainnet }),
            new HttpClient(new UnreachableSspHandler()));
        using var regtest = FakeOperator.Connect(FakeOperatorState.Accepting());

        string Identity(int account) => Convert.ToHexString(
            KeyDerivation.FromMnemonic(FakeOperator.Mnemonic, account).IdentityKey.PrivateKey.PubKey.ToBytes()).ToLowerInvariant();

        mainnet.DeriveIdentityPublicKeyHex(FakeOperator.Mnemonic).Should().Be(Identity(1));
        regtest.DeriveIdentityPublicKeyHex(FakeOperator.Mnemonic).Should().Be(Identity(0));
        var invalid = () => mainnet.DeriveIdentityPublicKeyHex("abandon abandon abandon");
        invalid.Should().Throw<SparkConfigurationException>();
    }
}
