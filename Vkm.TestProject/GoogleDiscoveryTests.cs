using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Vkm.Api.Data;
using Vkm.Api.Module;
using Vkm.Library.Interfaces.Service.Calendar;
using Vkm.Library.Interfaces.Service.Mail;
using Vkm.Library.Service.Google;
using Vkm.TestProject.Entities;

namespace Vkm.TestProject
{
    [TestClass]
    public class GoogleDiscoveryTests
    {
        [TestMethod]
        public void GoogleServiceIsDiscoverableAndSharedAcrossInterfaces()
        {
            var type = typeof(GoogleService);
            Assert.IsNotNull(type.GetConstructor(Type.EmptyTypes));
            Assert.IsTrue(typeof(IModule).IsAssignableFrom(type));
            var service = (GoogleService)Activator.CreateInstance(type);
            var modules = new SingleModuleService(service);
            var context = new GlobalContext(new GlobalServices(new TestOptionsService(), modules, null));
            Assert.AreSame(service, context.GetServices<IMailService>().Single());
            Assert.AreSame(service, context.GetServices<ICalendarService>().Single());
        }

        private class SingleModuleService : IModulesService
        {
            private readonly IModule _module;
            public SingleModuleService(IModule module) { _module = module; }
            public IEnumerable<T> GetModules<T>() where T : IModule => new[] { _module }.OfType<T>();
        }
    }
}