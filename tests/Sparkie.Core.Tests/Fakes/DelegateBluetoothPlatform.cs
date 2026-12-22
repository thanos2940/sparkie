using Sparkie.Core.Ble;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>Minimal <see cref="IBluetoothPlatform"/> delegating link creation to a callback or existing factory.</summary>
public sealed class DelegateBluetoothPlatform : IBluetoothPlatform, IBleLinkFactory
{
    private readonly Func<string, bool, IBleLink> _create;

    public DelegateBluetoothPlatform(Func<string, bool, IBleLink> create)
    {
        _create = create;
        Links = this;
    }

    public DelegateBluetoothPlatform(IBleLinkFactory links)
    {
        _create = links.Create;
        Links = links;
    }

    public IBleLinkFactory Links { get; }

    public IBleLink Create(string address, bool highThroughput) => _create(address, highThroughput);

    public IBleScanner CreateScanner() => throw new NotSupportedException();

    public Task<string?> CheckAvailabilityAsync() => Task.FromResult<string?>(null);
}
