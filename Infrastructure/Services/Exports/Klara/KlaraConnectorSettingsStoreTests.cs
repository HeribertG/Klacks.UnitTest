// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Proves the KLARA API key handling end to end with the real SettingsEncryptionService: the staged value is cipher
/// text, the generic settings list hands out the mask instead of the key, the store gives the readable key only to
/// the HTTP adapter, a removed key reads as "not set", and neither the key nor a broken mapping value reaches a log line.
/// </summary>

using Klacks.Api.Application.Handlers.Settings.Setting;
using Klacks.Api.Application.Queries.Settings.Settings;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Services.Settings;
using Klacks.Api.Infrastructure.Services.Exports.Klara;
using Klacks.UnitTest.Application.Services.Exports.Klara;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using SettingKeys = Klacks.Api.Application.Constants.Settings;
using SettingsModel = Klacks.Api.Domain.Models.Settings.Settings;

namespace Klacks.UnitTest.Infrastructure.Services.Exports.Klara;

[TestFixture]
public class KlaraConnectorSettingsStoreTests
{
    private const string PlainKey = "klara-live-key-SENTINEL-41";
    private const string BrokenMappingSentinel = "{\"baseHours\": SENTINEL-MAPPING";

    private SettingsEncryptionService _encryption = null!;
    private ISettingsRepository _repository = null!;
    private Dictionary<string, SettingsModel> _rows = null!;
    private KlaraTestKit.CapturingLoggerProvider _logs = null!;

    [SetUp]
    public void SetUp()
    {
        _encryption = new SettingsEncryptionService(new XorProtectionProvider(), Substitute.For<ILogger<SettingsEncryptionService>>());
        _rows = [];
        _repository = Substitute.For<ISettingsRepository>();
        _repository.GetSetting(Arg.Any<string>()).Returns(c => _rows.GetValueOrDefault(c.Arg<string>()));
        _repository.GetSettingNoTracking(Arg.Any<string>()).Returns(c => _rows.GetValueOrDefault(c.Arg<string>()));
        _repository.AddSetting(Arg.Any<SettingsModel>()).Returns(c =>
        {
            var row = c.Arg<SettingsModel>();
            _rows[row.Type] = row;
            return row;
        });
        _repository.PutSetting(Arg.Any<SettingsModel>()).Returns(c => c.Arg<SettingsModel>());
        _repository.UpsertSettingAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(c =>
        {
            _rows[c.ArgAt<string>(0)] = new SettingsModel { Id = Guid.NewGuid(), Type = c.ArgAt<string>(0), Value = c.ArgAt<string>(1) };
            return Task.CompletedTask;
        });
        _repository.GetSettingsByTypesAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(c => (IReadOnlyDictionary<string, string>)c.Arg<IEnumerable<string>>()
                .Where(_rows.ContainsKey)
                .ToDictionary(k => k, k => _rows[k].Value));
        _repository.GetSettingsList().Returns(_ => _rows.Values.ToList());
        _logs = new KlaraTestKit.CapturingLoggerProvider();
    }

    [TearDown]
    public void TearDown()
    {
        var entries = _logs.Entries;
        _logs.Dispose();
        foreach (var entry in entries)
        {
            entry.Message.ShouldNotContain(PlainKey);
            entry.Message.ShouldNotContain("SENTINEL-MAPPING");
            (entry.Exception?.ToString() ?? string.Empty).ShouldNotContain(PlainKey);
        }
    }

    [Test]
    public async Task TheKey_IsStoredEncrypted_AndReadableOnlyThroughTheStore()
    {
        var store = Store();

        await store.StageApiKeyAsync(PlainKey);

        var stored = _rows[SettingKeys.KLARA_API_KEY].Value;
        stored.ShouldStartWith("ENC:");
        stored.ShouldNotContain(PlainKey);
        (await store.GetApiKeyAsync()).ShouldBe(PlainKey);
        (await store.GetConfigurationAsync()).ApiKeySet.ShouldBeTrue();
    }

    [Test]
    public async Task TheSettingsList_MasksTheKey()
    {
        await Store().StageApiKeyAsync(PlainKey);
        var handler = new ListQueryHandler(_repository, _encryption, Substitute.For<ILogger<ListQueryHandler>>());

        var listed = (await handler.Handle(new ListQuery(), CancellationToken.None))
            .Single(s => s.Type == SettingKeys.KLARA_API_KEY);

        listed.Value.ShouldBe(SettingsMasking.MaskedValue);
    }

    [Test]
    public async Task ARemovedKey_ReadsAsNotSet()
    {
        var store = Store();
        await store.StageApiKeyAsync(PlainKey);

        await store.StageApiKeyRemovalAsync();

        (await store.GetApiKeyAsync()).ShouldBeNull();
        (await store.GetConfigurationAsync()).ApiKeySet.ShouldBeFalse();
    }

    [Test]
    public async Task ABrokenMapping_IsFlaggedWithoutLoggingItsValue()
    {
        _rows[SettingKeys.KLARA_WAGE_TYPE_MAPPING] = new SettingsModel
        {
            Type = SettingKeys.KLARA_WAGE_TYPE_MAPPING,
            Value = BrokenMappingSentinel,
        };

        var configuration = await Store().GetConfigurationAsync();

        configuration.MappingInvalid.ShouldBeTrue();
        _logs.Entries.ShouldContain(e => e.Level == LogLevel.Warning);
    }

    private KlaraConnectorSettingsStore Store() =>
        new(_repository, _encryption, _logs.CreateLogger<KlaraConnectorSettingsStore>());

    private sealed class XorProtectionProvider : IDataProtectionProvider, IDataProtector
    {
        private const byte Mask = 0x5A;

        public IDataProtector CreateProtector(string purpose) => this;

        public byte[] Protect(byte[] plaintext) => plaintext.Select(b => (byte)(b ^ Mask)).ToArray();

        public byte[] Unprotect(byte[] protectedData) => Protect(protectedData);
    }
}
