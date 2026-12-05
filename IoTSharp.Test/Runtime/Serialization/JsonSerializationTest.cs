using IoTSharp.Test;
using IoTSharp.Extensions;
using System.Collections.Generic;
using IoTSharp.Contracts;
using IoTSharp.Dtos;
using System.Text.Json;
using System.Text.Json.Nodes;
using System;
using Xunit;

namespace IoTSharp.Test.Runtime.Serialization
{
    /// <summary>集中验证 JsonSerializationTest 相关的测试行为。</summary>
    public class JsonSerializationTest
    {
        /// <summary>验证 TestJsonObject 对应的测试条件和结果。</summary>
        [Fact]
        public void TestJsonObject()
        {
            var jojb = JsonNodeParser.ParseNode("{\"aaa\":\"bbb\"}");
            Dictionary<string, object> keyValues = jojb.ToDictionary();
            Assert.Equal("bbb", keyValues["aaa"].ToString());
        }



        /// <summary>验证 TestDic 对应的测试条件和结果。</summary>
        [Fact]
        public void TestDic()
        {
            var sss = new Dictionary<string, object>();
            sss.Add("eee", "fff");
            sss.Add("ggg", "hhh");
            sss.Add("iii", "kkk");
            Assert.NotNull(JsonObjectSerializer.Serialize(sss));
        }

        /// <summary>验证 JsonSerializer_ApiResult_InstanceDto 对应的测试场景。</summary>
        [Fact]
        public void JsonSerializer_ApiResult_InstanceDto()
        {
            var js = new ApiResult<InstanceDto>(ApiCode.Success, "OK", new InstanceDto() { Installed = true, Version = DateTime.Now.ToString() });
            var json = JsonSerializer.Serialize(js);
            var result = JsonSerializer.Deserialize<ApiResult<InstanceDto>>(json, new JsonSerializerOptions() { IncludeFields = true });
            Assert.NotNull(result);
            Assert.NotNull(result.Data);
            Assert.Equal(js.Data.Installed, result.Data.Installed);
            Assert.Equal(js.Data.Version, result.Data.Version);
        }
    }
}
