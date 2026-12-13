using LiteDB;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Mappers;

namespace Overseer.PluginHost.Tests;

public class MachineMapperTests
{
  [Fact]
  public void InsertingANewMachineWritesTheGeneratedIdBackToTheEntity()
  {
    MachineMapper.Map();
    using var database = new LiteDatabase(new MemoryStream());
    var machines = database.GetCollection<Machine>("machines");

    var machine = new Machine { Name = "Printer", MachineType = "TestPrinter" };
    machines.Insert(machine);

    Assert.True(machine.Id > 0);
    Assert.Equal("Printer", machines.FindById(machine.Id).Name);
  }
}
