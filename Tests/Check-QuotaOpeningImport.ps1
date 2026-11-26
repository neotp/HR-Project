$ErrorActionPreference='Stop'
try {
$d=(Resolve-Path '.tmp/docker-verify-api').Path
$asp=Get-ChildItem 'C:/Program Files/dotnet/shared/Microsoft.AspNetCore.App' -Directory | Where-Object Name -like '8.*' | Select-Object -Last 1
[void][Reflection.Assembly]::LoadFrom((Join-Path $asp.FullName 'Microsoft.Extensions.Logging.Abstractions.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $d 'Npgsql.dll'))
$line=dotnet user-secrets list --project HrProject.Api | Where-Object { $_ -like 'ConnectionStrings:HrDatabase = *' } | Select-Object -First 1
$b=[Npgsql.NpgsqlConnectionStringBuilder]::new(($line -split ' = ',2)[1])
if ($b.Host -ne '172.17.17.103' -or $b.Database -ne 'hrm_db') { throw 'Configured database does not match requested target' }
$b.Timeout=8
$c=[Npgsql.NpgsqlConnection]::new($b.ConnectionString)
$c.Open()
$q=$c.CreateCommand()
$q.CommandTimeout=20

$t=$c.BeginTransaction()
$q.Transaction=$t
try {
$schema='quota_check_'+[Guid]::NewGuid().ToString('N')
$q.CommandText="CREATE SCHEMA $schema"
[void]$q.ExecuteNonQuery()
foreach($table in @('leave_quotas','leave_quota_history','leave_document_quota_allocations','leave_quota_movements','data_import_batches','data_import_column_defaults','application_pages','application_page_actions','employee_page_action_permissions','app_role_page_action_permissions')){
$q.CommandText="CREATE TABLE $schema.$table (LIKE public.$table INCLUDING ALL)"
[void]$q.ExecuteNonQuery()
}
$q.CommandText=@"
CREATE TABLE $schema.leave_types(id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,code VARCHAR(30),name_th TEXT,is_active BOOLEAN);
CREATE TABLE $schema.leave_documents(id BIGINT PRIMARY KEY,creator_employee_id VARCHAR(50),creator_name VARCHAR(200),leave_type_id BIGINT,status VARCHAR(40),leave_date DATE,leave_hours NUMERIC(10,2),document_no VARCHAR(50),quota_exempt BOOLEAN DEFAULT FALSE);
SELECT pg_get_functiondef(p.oid) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='public' AND p.proname IN ('reserve_leave_document_quota','ensure_projected_vacation_quota','manage_leave_document_quota_allocations','track_leave_quota_master_movement')
"@
$r=$q.ExecuteReader()
$definitions=@()
do { while($r.Read()){ $definitions+= $r.GetString(0) } } while($r.NextResult())
$r.Close()
foreach($definition in $definitions){
$q.CommandText=$definition.Replace('public.',"$schema.")
[void]$q.ExecuteNonQuery()
}
$migration=Get-Content 'Database/Scripts/119_add_quota_opening_balance_import.sql' -Raw
$migration=$migration.Replace('public.',"$schema.").Replace("n.nspname='public'","n.nspname='$schema'")
$migration=$migration -replace '(?m)^BEGIN;\s*','' -replace '(?m)^COMMIT;\s*',''
$q.CommandText=$migration
[void]$q.ExecuteNonQuery()
[void]$q.ExecuteNonQuery()
$q.CommandText=@"
CREATE TRIGGER quota_master AFTER INSERT OR UPDATE OR DELETE ON $schema.leave_quotas FOR EACH ROW EXECUTE FUNCTION $schema.track_leave_quota_master_movement();
CREATE TRIGGER document_quota AFTER INSERT OR UPDATE OF document_no,creator_employee_id,leave_type_id,leave_date,leave_hours,status ON $schema.leave_documents FOR EACH ROW WHEN (NOT NEW.quota_exempt) EXECUTE FUNCTION $schema.manage_leave_document_quota_allocations();
INSERT INTO $schema.leave_types(id,code,name_th,is_active) OVERRIDING SYSTEM VALUE VALUES(1,'SICK','TEST',TRUE);
INSERT INTO $schema.leave_quotas(employee_id,leave_type_id,quota_year,quota_hours,used_hours,opening_used_hours,created_by,created_by_name,updated_by,updated_by_name)
VALUES('CHECK',1,EXTRACT(YEAR FROM CURRENT_DATE),96,24,24,'TEST','TEST','TEST','TEST');
"@
[void]$q.ExecuteNonQuery()
function AssertBalance([decimal]$expected,[string]$label){
$q.CommandText="SELECT 96-COALESCE(SUM(allocated_hours),0) FROM $schema.leave_quota_effective_allocations WHERE released_at IS NULL"
if([decimal]$q.ExecuteScalar() -ne $expected){throw "Effective balance failed: $label"}
$q.CommandText="SELECT SUM(change_hours) FROM $schema.leave_quota_movements"
if([decimal]$q.ExecuteScalar() -ne $expected){throw "Movement balance failed: $label"}
Write-Output "PASS: $label"
}
AssertBalance 72 'opening usage agrees with imported remaining'
$q.CommandText="INSERT INTO $schema.leave_documents VALUES(1,'CHECK','TEST',1,'APPROVED',CURRENT_DATE,8,'CHECK-1',FALSE)"
[void]$q.ExecuteNonQuery()
AssertBalance 64 'new leave deducts from imported remaining'
$q.CommandText="UPDATE $schema.leave_quotas SET opening_used_hours=32,used_hours=40"
[void]$q.ExecuteNonQuery()
AssertBalance 56 'reimport subtracts active document use from file usage'
$q.CommandText="UPDATE $schema.leave_quotas SET opening_used_hours=32,used_hours=40"
[void]$q.ExecuteNonQuery()
AssertBalance 56 'repeat import does not duplicate usage'
$q.CommandText="UPDATE $schema.leave_documents SET status='CANCELLED' WHERE id=1"
[void]$q.ExecuteNonQuery()
AssertBalance 64 'cancel returns real leave without returning opening usage'
$q.CommandText="INSERT INTO $schema.leave_documents VALUES(2,'CHECK','TEST',1,'APPROVED',CURRENT_DATE,8,'HISTORY-2',TRUE)"
[void]$q.ExecuteNonQuery()
AssertBalance 64 'historical exempt leave does not deduct quota'
$q.CommandText="SELECT count(*) FROM $schema.leave_document_quota_allocations WHERE leave_document_id=2"
if([long]$q.ExecuteScalar() -ne 0){throw 'Historical leave created reservation'}
Write-Output 'PASS: migration applies twice and historical records have no reservations'
} finally {
$t.Rollback()
$t.Dispose()
$c.Dispose()
Write-Output 'Rolled back all isolated test objects. Production data unchanged.'
}
} catch { $e=$_.Exception; while($e){ Write-Output ($e.GetType().FullName + ': ' + $e.Message); $e=$e.InnerException }; exit 1 }


