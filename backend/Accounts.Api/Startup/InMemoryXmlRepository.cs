using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace Accounts.Api.Startup;

/// <summary>Data Protection keys kept in memory (the API has nothing that needs them to survive a restart).</summary>
public sealed class InMemoryXmlRepository : IXmlRepository
{
    private readonly List<XElement> _elements = [];

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        lock (_elements)
            return _elements.Select(e => new XElement(e)).ToList();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        lock (_elements)
            _elements.Add(new XElement(element));
    }
}
