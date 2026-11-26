$ErrorActionPreference='Stop'
$setup=(Get-Content 'Tests/Check-QuotaOpeningImport.ps1' -Raw) -split '\$t=\$c.BeginTransaction\(\)',2
$checks=@'
$t=$c.BeginTransaction()
$q.Transaction=$t
try {
    $schema='job_import_check_'+[Guid]::NewGuid().ToString('N')
    $q.CommandText="CREATE SCHEMA $schema; CREATE TABLE $schema.pre_employees (LIKE public.pre_employees INCLUDING ALL); CREATE TABLE $schema.employee_recruit_document_links (LIKE public.employee_recruit_document_links INCLUDING ALL)"
    [void]$q.ExecuteNonQuery()
    $code=Get-Content 'HrProject.JobApplicationImporter/JobApplicationImporter.cs' -Raw
    $insertSql=[regex]::Match($code,'const string sql = """([\s\S]*?)""";').Groups[1].Value.Replace('public.',"$schema.")
    $url='https://recruit.example.test/application/123'
    function ImportRow {
        $q.Parameters.Clear()
        $q.CommandText=$insertSql
        $names=[regex]::Matches($insertSql,'@(\w+)') | ForEach-Object {$_.Groups[1].Value} | Sort-Object -Unique
        foreach($name in $names) {
            if($name -in @('source_payload','employee_data')) {$q.Parameters.Add($name,[NpgsqlTypes.NpgsqlDbType]::Jsonb).Value='{}'}
            elseif($name -eq 'start_date') {$q.Parameters.Add($name,[NpgsqlTypes.NpgsqlDbType]::Date).Value=[DBNull]::Value}
            else {
                $value=switch($name){'source_system' {'JOB_APPLICATION'} 'source_reference_id' {'CHECK-123'} 'recruit_url' {$url} default {'CHECK'}}
                $q.Parameters.Add($name,[NpgsqlTypes.NpgsqlDbType]::Text).Value=$value
            }
        }
        $reader=$q.ExecuteReader()
        $result='SKIP'
        if($reader.Read()) {$result=if($reader.GetBoolean(1)){'INSERT'}else{'UPDATE'}}
        $reader.Close()
        $q.Parameters.Clear()
        return $result
    }
    if((ImportRow) -ne 'INSERT'){throw 'Initial import failed'}
    $q.CommandText="UPDATE $schema.pre_employees SET recruit_url=NULL,status='READY',employee_data='{`"manual`":true}',created_employee_id=42"
    [void]$q.ExecuteNonQuery()
    if((ImportRow) -ne 'UPDATE'){throw 'Missing Recruit URL not backfilled'}
    $q.CommandText="SELECT count(*) FROM $schema.pre_employees WHERE recruit_url='$url' AND status='READY' AND employee_data->>'manual'='true' AND source_payload->>'URL'='$url'"
    if([long]$q.ExecuteScalar() -ne 1){throw 'Backfill overwrote reviewed data'}
    Write-Output 'PASS: existing application gains missing URL without replacing reviewed data'
    if((ImportRow) -ne 'SKIP'){throw 'Repeat import should skip existing URL'}
    $url='https://recruit.example.test/different'
    if((ImportRow) -ne 'SKIP'){throw 'Existing Recruit URL must not be overwritten'}
    Write-Output 'PASS: repeat imports are idempotent and preserve an existing Recruit URL'
    $linkSql=[regex]::Match($code,'var link=new NpgsqlCommand\("""([\s\S]*?)"""').Groups[1].Value.Replace('public.',"$schema.")
    $q.CommandText=$linkSql
    $q.Parameters.AddWithValue('id',[long]42) | Out-Null
    $q.Parameters.AddWithValue('url','https://recruit.example.test/application/123') | Out-Null
    [void]$q.ExecuteNonQuery()
    [void]$q.ExecuteNonQuery()
    $q.Parameters.Clear()
    $q.CommandText="SELECT count(*) FROM $schema.employee_recruit_document_links WHERE employee_id=42"
    if([long]$q.ExecuteScalar() -ne 1){throw 'Recruit links duplicated'}
    Write-Output 'PASS: converted employee receives one Recruit document link'
} finally {
    $t.Rollback();$t.Dispose();$c.Dispose()
    Write-Output 'Rolled back all isolated test objects. Production data unchanged.'
}
} catch { Write-Output $_.Exception.Message; exit 1 }
'@
& ([scriptblock]::Create($setup[0]+$checks))
