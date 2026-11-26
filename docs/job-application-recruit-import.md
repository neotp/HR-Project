# Pre-Employee จาก Job Application

ไฟล์ต้องมีหัวคอลัมน์ Name Thai, Name Eng, เลขที่ใบสมัคร และ URL ช่อง URL เว้นว่างได้ แต่หากมีค่าต้องเป็นลิงก์ http://, https:// หรือ notes:// ความยาวไม่เกิน 2048 ตัวอักษร

- URL เก็บใน Pre-Employee เพื่อส่งเข้าแท็บเอกสาร Recruit เมื่อสร้างเป็น Employee
- ใบสมัครที่ไม่มีเลขที่นำเข้าได้ ระบบสร้าง Source Reference ID ภายในจาก URL หรือข้อมูลต้นทาง เพื่อให้รันซ้ำได้โดยไม่สร้างรายการเดิมเพิ่ม
- ถ้านำเข้าเลขที่ใบสมัครเดิมอีกครั้ง ระบบเติมเฉพาะ URL ที่ยังว่าง โดยไม่ทับข้อมูลที่ HR ตรวจแก้และไม่เปลี่ยนสถานะ
- ถ้า Pre-Employee เดิมสร้างเป็น Employee แล้ว การเติม URL จะเพิ่มลิงก์เอกสาร Recruit ให้ Employee ด้วย และป้องกันลิงก์ซ้ำ
- URL เดิมที่มีค่าแล้วจะไม่ถูกเขียนทับจากการนำเข้าซ้ำ
- ไม่นำคอลัมน์ระยะเวลา เดือน/ปี ถึง เดือน/ปี, ตำแหน่ง/หน้าที่ และบริษัทฯ ที่ทำงาน ไปใส่ WorkHistory หรือ PreviousWorkPeriod/PreviousPosition/PreviousCompany ข้อมูลต้นฉบับยังเก็บใน source_payload เพื่ออ้างอิง
- การเปลี่ยนนี้ไม่ลบประวัติการทำงานที่มีอยู่แล้วหรือที่ HR กรอกเอง

ใช้ Scripts/Import-JobApplications.ps1 ตามเดิม ตัวนำเข้ารายงาน inserted, updated (เติม URL), skipped และ invalid รองรับ --dry-run ก่อนนำเข้า

ตรวจสอบด้วย Tests/HrProject.DataImport.Checks และ Tests/Check-JobApplicationImport.ps1 ซึ่งทดสอบการเติม URL และลิงก์ Recruit ใน schema จำลองแล้ว rollback ทั้งหมด
