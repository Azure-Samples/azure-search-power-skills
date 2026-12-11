// Copyright (c) Microsoft. All rights reserved.  
// Licensed under the MIT License. See LICENSE file in the project root for full license information.  

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AzureCognitiveSearch.PowerSkills.Tests.HelloWorldTests
{
    [TestClass]
    public class HelloWorldTests
    {
        private static readonly Template.HelloWorld.HelloWorld Skill = new(NullLogger<Template.HelloWorld.HelloWorld>.Instance);

        [TestMethod]
        public async Task HelloWorld()
        {
            var greeting = await Helpers.QuerySkill(
                Skill.RunHelloWorld,
                new { Name = "World" },
                "greeting"
            ) as string;
            Assert.AreEqual("Hello, World", greeting);
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("{ not json")]
        [DataRow("{\"values\":[null]}")]
        [DataRow("{\"values\":[{\"recordId\":\"1\",\"data\":{\"name\":\"World\"}},null]}")]
        public async Task InvalidRequestBodyReturnsBadRequest(string body)
        {
            var result = await Skill.RunHelloWorld(Helpers.CreateRequest(body));
            Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        }
    }
}