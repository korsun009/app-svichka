using System.Text.Json.Nodes;
using CodexAccountSwitcher.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CodexAccountSwitcher.Tests;

public class ComposerDraftTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoversMissingLocalMessageAndLeavesNewerDraftAndCloudAlone(bool sqlite)
    {
        var home = Directory.CreateTempSubdirectory("svichka-drafts-").FullName;
        const string field = "composer-prompt-drafts-v2";
        var first = "local:" + Guid.NewGuid().ToString();
        var second = "local:" + Guid.NewGuid().ToString();
        var path = SqliteRendererState.PathIn(home);
        var json = Path.Combine(home, ".codex-global-state.json");
        SqliteConnection Open()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=path,Pooling=false}.ToString());
            db.Open();
            return db;
        }
        void Write(JsonObject map)
        {
            if (!sqlite) {File.WriteAllText(json,new JsonObject { [LocalSidebarTransfer.Atoms]=new JsonObject{[field]=map}}.ToJsonString());return;}
            using var db=Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="pragma user_version=1; create table if not exists settings(scope text,key text,value text,primary key(scope,key)); insert or replace into settings values('atom',$key,$value)";
            cmd.Parameters.AddWithValue("$key",field);
            cmd.Parameters.AddWithValue("$value",map.ToJsonString());
            cmd.ExecuteNonQuery();
        }
        try
        {
            var document=new JsonObject {["prompt"]="unsubmitted",["fileAttachments"]=new JsonArray("picture.png")};
            Write(new JsonObject{[first]=document,[second]="old",["cloud:other"]="private"});
            var snapshot=ChatMonitorWorker.CaptureDraftsForTransition(home);
            Write(new JsonObject{[second]="new"});
            Assert.Equal(1,snapshot.Restore(home));
            Assert.Equal(0,snapshot.Restore(home));
            Assert.Equal(2, snapshot.Available);
            JsonNode? restored;
            if(sqlite){
                using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="select value from settings where scope='atom'";restored=JsonNode.Parse((string)cmd.ExecuteScalar()!);
            }else restored=JsonNode.Parse(File.ReadAllText(json))![LocalSidebarTransfer.Atoms]![field];
            Assert.True(JsonNode.DeepEquals(document,restored![first]));
            Assert.Equal("new",restored[second]!.GetValue<string>());
            Assert.Null(restored["cloud:other"]);
            Write(new JsonObject{[first] = new JsonObject{["prompt"] = "", ["pullRequestChecks"] = new JsonArray()}, [second] = "latest"});
            Assert.Equal(1, snapshot.Restore(home, afterLaunch: true));
            Assert.Equal(2, snapshot.Available);
            Assert.Equal(1, snapshot.Restored);
            Assert.False(snapshot.Incomplete);
        }
        finally {Directory.Delete(home,true);}
    }
}
