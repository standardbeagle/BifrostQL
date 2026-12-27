# BifrostQL.Aws

Stores the files of BifrostQL file columns in AWS S3 or an S3-compatible service.

```csharp
using BifrostQL.Aws;

AwsStorageRegistration.Register();   // before the host is built
```

Then set `provider: s3` in a table's storage metadata.

Guide: <https://standardbeagle.github.io/BifrostQL/guides/file-storage/>
