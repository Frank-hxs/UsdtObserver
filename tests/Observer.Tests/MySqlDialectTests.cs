using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class MySqlDialectTests
{
    private static string Compact(string value) => string.Concat(value.Where(character => !char.IsWhiteSpace(character)));

    [Fact]
    public void ParametersAndReservedKeyAreRewrittenOutsideQuotedTextOnly()
    {
        var plan = MySqlSqlDialect.GetPlan("SELECT Key,'$id;Key','it''s $other',`Existing` FROM Settings WHERE Key=$key -- $comment\n AND Value=$value;");
        Assert.Equal("SELECT`Key`,'$id;Key','it''s$other',`Existing`FROMSettingsWHERE`Key`=@keyANDValue=@value", Compact(plan.CommandText));
        Assert.Equal(MySqlAffectedRowsStrategy.Native, plan.AffectedRowsStrategy);
    }

    [Fact]
    public void ScalarMinMaxAreDistinctFromAggregatesIncludingNestedCalls()
    {
        var plan = MySqlSqlDialect.GetPlan("SELECT MAX(MAX(l.UntilUtc,COALESCE((SELECT MAX(o.DeadlineUtc) FROM CObservations o),0))),MIN($a,$b),MAX(Id),CAST(Value AS INTEGER),last_insert_rowid() FROM FollowLinks l");
        var sql = Compact(plan.CommandText);
        Assert.Contains("MAX(GREATEST(l.UntilUtc,COALESCE((SELECTMAX(o.DeadlineUtc)FROMCObservationso),0)))", sql);
        Assert.Contains("LEAST(@a,@b)", sql);
        Assert.Contains("MAX(Id)", sql);
        Assert.Contains("CAST(ValueASSIGNED)", sql);
        Assert.Contains("LAST_INSERT_ID()", sql);
    }

    [Fact]
    public void JsonExtractPreservesSqliteScalarNullAndBooleanSemanticsAndQuotesDynamicKeys()
    {
        var plan = MySqlSqlDialect.GetPlan("SELECT json_extract(m.Config,'$.Address'),json_extract(m.Config,'$.Enabled') FROM Monitors m WHERE json_extract($policies,'$.'||m.Id)=$policy");
        var sql = Compact(plan.CommandText);
        Assert.Contains("WHEN'BOOLEAN'THENIF(JSON_UNQUOTE(", sql);
        Assert.Contains("='true',1,0)WHEN'NULL'THENNULLELSEJSON_UNQUOTE(", sql);
        Assert.Contains("JSON_EXTRACT(@policies,CONCAT('$.',JSON_QUOTE(m.Id)))", sql);
        Assert.Contains("'$.Enabled'", sql);
        Assert.DoesNotContain("$policies", sql);
    }

    [Fact]
    public void JsonEachHasTypedBoundedArrayProjection()
    {
        var sql = Compact(MySqlSqlDialect.GetPlan("SELECT o.Id FROM CObservations o WHERE o.Id IN(SELECT value FROM json_each($ids)) LIMIT 256").CommandText);
        Assert.Contains("JSON_TABLE(@ids,'$[*]'COLUMNS(valueBIGINTPATH'$'))AS__observer_json", sql);
        Assert.EndsWith("LIMIT256", sql);
    }

    [Fact]
    public void DuplicateIgnoreDoesNotSuppressForeignKeyOrDataErrors()
    {
        foreach (var source in new[]
        {
            "INSERT OR IGNORE INTO ObservedAddresses VALUES($m,$a,$s)",
            "INSERT INTO ObservedAddresses SELECT $data,Sender,substr(Sender,-4) FROM AddressStaging WHERE ScopeId=$id ON CONFLICT DO NOTHING",
            "INSERT INTO Settings VALUES($key,$value) ON CONFLICT(Key) DO NOTHING"
        })
        {
            var plan = MySqlSqlDialect.GetPlan(source);
            Assert.Contains("ON DUPLICATE KEY UPDATE", plan.CommandText);
            Assert.DoesNotContain("INSERT IGNORE", plan.CommandText);
            Assert.DoesNotContain("OR IGNORE", plan.CommandText);
            Assert.Equal(MySqlAffectedRowsStrategy.Native, plan.AffectedRowsStrategy);
        }
    }

    [Fact]
    public void ValueUpsertReportsSqliteMatchedRowWhileSelectUpsertKeepsNativeCount()
    {
        var values = MySqlSqlDialect.GetPlan("INSERT INTO Settings VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value");
        Assert.Equal(MySqlAffectedRowsStrategy.NormalizeSingleUpsert, values.AffectedRowsStrategy);
        Assert.Contains("`Value`=VALUES(`Value`)", Compact(values.CommandText));
        var select = MySqlSqlDialect.GetPlan("INSERT INTO Events(EventKey,TxIndex) SELECT EventKey,TxIndex FROM AddressStaging ON CONFLICT(EventKey) DO UPDATE SET TxIndex=MAX(Events.TxIndex,excluded.TxIndex)");
        Assert.Equal(MySqlAffectedRowsStrategy.Native, select.AffectedRowsStrategy);
        Assert.Contains("GREATEST(Events.TxIndex,VALUES(`TxIndex`))", Compact(select.CommandText));
    }

    [Theory]
    [InlineData("INSERT INTO AddressStaging VALUES($scope,$key,$height,$hash,$tx,$ordinal,$from,$to,$amount,$time,$order) ON CONFLICT(ScopeId,EventKey) DO UPDATE SET EventKey=excluded.EventKey WHERE AddressStaging.Height=excluded.Height AND AddressStaging.BlockHash=excluded.BlockHash AND AddressStaging.TxHash=excluded.TxHash AND AddressStaging.Ordinal=excluded.Ordinal AND AddressStaging.Sender=excluded.Sender AND AddressStaging.Recipient=excluded.Recipient AND AddressStaging.Amount=excluded.Amount AND AddressStaging.TimeUtc=excluded.TimeUtc")]
    [InlineData("INSERT INTO ScannedBlocks(MonitorId,Height,Hash,ParentHash,TimeUtc,AnchorUtc) VALUES($m,$h,$hash,$parent,$time,$anchor) ON CONFLICT(MonitorId,Height) DO UPDATE SET AnchorUtc=excluded.AnchorUtc WHERE ScannedBlocks.Hash=excluded.Hash AND ScannedBlocks.ParentHash=excluded.ParentHash AND ScannedBlocks.TimeUtc=excluded.TimeUtc")]
    [InlineData("INSERT INTO Events(EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex) VALUES($key,$data,$height,$hash,$tx,$ordinal,$from,$to,$amount,$time,$index) ON CONFLICT(EventKey) DO UPDATE SET TxIndex=MAX(Events.TxIndex,excluded.TxIndex) WHERE Events.MonitorId=excluded.MonitorId AND Events.Height=excluded.Height AND Events.BlockHash=excluded.BlockHash AND Events.TxHash=excluded.TxHash AND Events.Ordinal=excluded.Ordinal AND Events.Sender=excluded.Sender AND Events.Recipient=excluded.Recipient AND Events.Amount=excluded.Amount AND Events.TimeUtc=excluded.TimeUtc")]
    public void AllThreeEvidenceConflictGuardsHaveExplicitAppliedResult(string source)
    {
        var plan = MySqlSqlDialect.GetPlan(source);
        Assert.Equal(MySqlAffectedRowsStrategy.ConditionalAppliedFlag, plan.AffectedRowsStrategy);
        Assert.StartsWith("SET @observer_applied=1;", plan.CommandText);
        Assert.Contains("@observer_applied:=IF(", plan.CommandText);
        Assert.EndsWith("SELECT @observer_applied AS __observer_applied", plan.CommandText);
        Assert.DoesNotContain("excluded .", plan.CommandText);
        Assert.DoesNotContain("DO UPDATE", plan.CommandText);
    }

    [Fact]
    public void AddressScopeChangeEvaluatesOldScopeBeforeOverwritingIt()
    {
        const string source = "INSERT INTO AddressBindings(WatchId,ScopeId) VALUES($w,$s) ON CONFLICT(WatchId) DO UPDATE SET ScopeId=excluded.ScopeId,StartUtc=CASE WHEN AddressBindings.ScopeId=excluded.ScopeId THEN AddressBindings.StartUtc ELSE 0 END";
        var sql = Compact(MySqlSqlDialect.GetPlan(source).CommandText);
        Assert.Contains("UPDATE`StartUtc`=CASEWHENAddressBindings.ScopeId=VALUES(`ScopeId`)THENAddressBindings.StartUtcELSE0END,`ScopeId`=VALUES(`ScopeId`)", sql);
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM(SELECT 1 FROM TransferAlerts LIMIT 1000)", "AS__observer_derived")]
    [InlineData("SELECT * FROM(SELECT * FROM(SELECT Id FROM TransferAlerts ORDER BY Id LIMIT 100) UNION ALL SELECT * FROM(SELECT Id FROM TransferAlerts LIMIT 100)) ORDER BY Id LIMIT 100", "AS__observer_derived")]
    [InlineData("DELETE FROM AddressWindows WHERE ScopeId=$id AND Id NOT IN(SELECT Id FROM AddressWindows WHERE ScopeId=$id ORDER BY Id DESC LIMIT 256)", "SELECTIdFROM(SELECTIdFROMAddressWindows")]
    [InlineData("UPDATE FollowLinks SET State='Deferred' WHERE Id=(SELECT l.Id FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId WHERE l.State='Valid' ORDER BY l.FirstUtc,l.Id LIMIT 1)", "AS__observer_follow_target")]
    public void DerivedAndSelfMutationQueriesHaveMaterializedNamedSubqueries(string source, string expected)
    {
        Assert.Contains(expected, Compact(MySqlSqlDialect.GetPlan(source).CommandText));
    }

    [Fact]
    public void ScopeGroupExplicitlyGroupsSelectedAndOrderedKeys()
    {
        var sql = Compact(MySqlSqlDialect.GetPlan("SELECT s.Id,s.DataId,s.Address,s.StartBlock,MAX(o.DeadlineUtc) FROM CObservations o JOIN AddressScopes s ON s.Id=o.DataId LEFT JOIN RecentAddressScopes r ON r.ScopeId=s.Id GROUP BY s.Id ORDER BY COALESCE(r.LastCheckedUtc,0),s.NextAttemptUtc,s.LastPageUtc,MIN(o.Id) LIMIT $limit").CommandText);
        Assert.Contains("GROUPBYs.Id,s.DataId,s.Address,s.StartBlock,s.NextAttemptUtc,s.LastPageUtc,r.LastCheckedUtcORDERBY", sql);
        Assert.Contains("MAX(o.DeadlineUtc)", sql);
    }

    [Fact]
    public void GroupedObservationDiscoveryUsesLatestSeedAndPreservesPriorityLimit()
    {
        const string source = "INSERT INTO CObservations(WatchId,LinkId,SecondKey) SELECT l.WatchId,l.Id,e.EventKey FROM FollowLinks l JOIN Events e ON e.Sender=l.ScopeId WHERE l.State='Valid' GROUP BY l.WatchId,e.EventKey ORDER BY CASE WHEN e.TimeUtc>=$recent THEN 0 ELSE 1 END,l.Priority DESC,e.Id,l.Id LIMIT $slots ON CONFLICT(WatchId,SecondKey) DO UPDATE SET LinkId=excluded.LinkId";
        var sql = Compact(MySqlSqlDialect.GetPlan(source).CommandText);
        Assert.Contains("ROW_NUMBER()OVER(PARTITIONBYl.WatchId,e.EventKeyORDERBYl.FirstUtcDESC,l.IdDESC)", sql);
        Assert.Contains("WHERE__observer_rank=1ORDERBY__observer_o0,__observer_o1DESC,__observer_o2,__observer_o3LIMIT@slots", sql);
        Assert.DoesNotContain("GROUPBY", sql);
        Assert.Contains("ONDUPLICATEKEYUPDATE`LinkId`=VALUES(`LinkId`)", sql);
    }

    [Fact]
    public void GroupedFollowAlertsChooseDeterministicSeedWithoutAddingAnUnrequestedLimit()
    {
        const string source = "INSERT INTO TransferAlerts(WatchId,EventKey,FirstHash) SELECT l.WatchId,'follow:'||e.EventKey,l.FirstHash FROM FollowLinks l JOIN Events e ON e.Sender=l.ScopeId WHERE l.State='Valid' GROUP BY l.WatchId,e.EventKey ON CONFLICT(WatchId,EventKey) DO NOTHING";
        var sql = Compact(MySqlSqlDialect.GetPlan(source).CommandText);
        Assert.Contains("ROW_NUMBER()OVER(PARTITIONBYl.WatchId,e.EventKeyORDERBYl.FirstUtcDESC,l.IdDESC)", sql);
        Assert.Contains("WHERE__observer_rank=1ONDUPLICATEKEYUPDATE", sql);
        Assert.DoesNotContain("LIMIT", sql);
        Assert.Contains("'follow:'||e.EventKey", sql);
    }

    [Fact]
    public void FollowScopeGroupingKeepsAggregateOfScalarMaximum()
    {
        const string source = "SELECT s.Id,s.DataId,s.Address,s.StartBlock,MAX(MAX(l.UntilUtc,COALESCE((SELECT MAX(o.DeadlineUtc) FROM CObservations o WHERE o.LinkId=l.Id),0))) FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId LEFT JOIN RecentAddressScopes r ON r.ScopeId=s.Id WHERE l.State='Valid' GROUP BY s.Id ORDER BY COALESCE(r.LastCheckedUtc,0),MAX(l.Priority) DESC,s.NextAttemptUtc,s.LastPageUtc,MIN(l.Id) LIMIT $limit";
        var sql = Compact(MySqlSqlDialect.GetPlan(source).CommandText);
        Assert.Contains("MAX(GREATEST(l.UntilUtc,COALESCE((SELECTMAX(o.DeadlineUtc)", sql);
        Assert.Contains("GROUPBYs.Id,s.DataId,s.Address,s.StartBlock,s.NextAttemptUtc,s.LastPageUtc,r.LastCheckedUtc", sql);
        Assert.Contains("MAX(l.Priority)DESC", sql);
    }

    [Fact]
    public void MultiStatementRuntimeBatchesRetainStatementsAndDoNotNormalizeTheirSum()
    {
        var plan = MySqlSqlDialect.GetPlan("INSERT INTO Settings VALUES('CanonicalRevision','1') ON CONFLICT(Key) DO UPDATE SET Value=CAST(Value AS INTEGER)+1; UPDATE Monitors SET Height=$height WHERE Id=$id;");
        Assert.Equal(MySqlAffectedRowsStrategy.Native, plan.AffectedRowsStrategy);
        Assert.Contains("; UPDATE Monitors", plan.CommandText);
        Assert.Contains("CAST(ValueASSIGNED)", Compact(plan.CommandText));
    }

    [Fact]
    public void NativeFunctionNamesAreAdjacentToOpeningParentheses()
    {
        var sql = MySqlSqlDialect.GetPlan("SELECT COUNT(*),MAX(Id),COALESCE(SUM(WalletCount),0) FROM VaultHeader").CommandText;
        Assert.Contains("COUNT(", sql); Assert.Contains("MAX(", sql); Assert.Contains("COALESCE(", sql); Assert.Contains("SUM(", sql);
        Assert.DoesNotContain("COUNT (", sql);
    }

    [Theory]
    [InlineData("PRAGMA user_version")]
    [InlineData("CREATE TABLE Unknown(Id INTEGER PRIMARY KEY)")]
    [InlineData("SELECT name FROM sqlite_schema")]
    [InlineData("SELECT Id FROM Events WHERE EventKey GLOB '*'")]
    [InlineData("INSERT INTO Unknown VALUES($id) ON CONFLICT DO NOTHING")]
    [InlineData("INSERT INTO Events(EventKey) VALUES($key) ON CONFLICT(Unknown) DO NOTHING")]
    [InlineData("INSERT INTO Settings VALUES($key,$value),($key2,$value2) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value")]
    [InlineData("INSERT INTO Settings VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value WHERE Value<>''")]
    [InlineData("SELECT Chain,Address FROM OwnWallets GROUP BY Chain")]
    [InlineData("SELECT s.Id FROM AddressScopes s GROUP BY s.Id")]
    [InlineData("SELECT 'unterminated")]
    public void UnsupportedExplicitSqlFailsClosed(string source) =>
        Assert.Throws<NotSupportedException>(() => MySqlSqlDialect.GetPlan(source));
}
