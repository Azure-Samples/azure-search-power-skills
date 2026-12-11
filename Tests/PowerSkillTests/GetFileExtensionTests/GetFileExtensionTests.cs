// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FileExtensionSkill = AzureCognitiveSearch.PowerSkills.Utils.GetFileExtension.GetFileExtension;

namespace AzureCognitiveSearch.PowerSkills.Tests.GetFileExtensionTests
{
    [TestClass]
    public class GetFileExtensionTests
    {
        private readonly FileExtensionSkill skill = new(NullLogger<FileExtensionSkill>.Instance);

        [TestMethod]
        [DataRow(@"some.folder\report.final.pdf", ".pdf", "report.final")]
        [DataRow("some.folder/readme", "", "readme")]
        public async Task ExtractsFilenameOnLinuxAndWindows(string name, string extension, string fileName)
        {
            var result = await Helpers.QueryFunction(Helpers.BuildPayload(new { documentName = name }), skill.RunGetFileExtension);

            var record = result.Values.Single();
            Assert.AreEqual(extension, record.Data["extension"]);
            Assert.AreEqual(fileName, record.Data["fileName"]);
            Assert.HasCount(0, record.Errors);
        }

        [TestMethod]
        public async Task RejectsMalformedRequest()
        {
            var result = await skill.RunGetFileExtension(Helpers.CreateRequest("{ not json"));
            Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        }
    }
}
