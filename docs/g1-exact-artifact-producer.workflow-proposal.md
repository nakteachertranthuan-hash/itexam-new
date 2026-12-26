# Review proposal: exact integrated G1+ lab-only artifact production

**Not an active workflow.** Current final integrated candidate/44-45 migration order and SHA are not selected. Do not copy this into .github/workflows or move any ref until root reviews and approves the exact planned commit. No master/hosting/production action.

## Commit and run gating

1. Wait for primary's final reviewed integrated application/schema head (including AUTH01, EXAM03 projection and chosen throttle follow-up, if applicable), exact full CI green. Record its SHA and ordered EF IDs. The code/config/migrations are frozen for this **single-user isolated route/role/CSRF** proof, not a capacity or release decision.
2. Prepare a *new, non-force* commit object with that exact head as parent. Only tooling and workflow files are added/edited:
   - `tools/G1RouteLabPins.ps1`, `tools/New-G1RouteRuntimeOverlay.ps1`, `tools/New-G1RouteStaticSchema.ps1`, `tools/G1RouteSchemaScripts.cs` from reviewed dormant lab tooling.
   - `tools/g1-route-reviewed-migration-ids.txt` with the exact ordered candidate IDs (historical 42 plus shared 43 plus every actual later reviewed ID), LF UTF-8 no BOM.
   - `tools/g1-route-producer-approval.json` marker with exact reviewed parent SHA, expected Git blob SHAs of the four producer files, reviewed IDs file Git blob, canonical LF SHA256 of IDs, and exact 7 changed paths (four tools, ID file, marker, existing integrated workflow). Nothing in runtime source/SQL/config/model/Views changes in this packaging-only commit.
   - Edit existing `.github/workflows/technical-audit-next-integrated.yml` to append the reviewed packaging steps **after** the full unfiltered Windows release/Razor/NUnit/LocalDB and browser corpus succeed. Keep existing mandatory tests and artifact uploads.
3. Read the resulting detached commit SHA/tree and exact 7-path diff, verify migration IDs/source parity, independently review, and obtain root approval of that SHA before non-force updating only `refactor/technical-audit-next-integrated`. This gives a known exact commit SHA without a self-referential hardcoded commit hash. Do not silently enable later runs: package only when marker was added/modified by the **current** HEAD commit and its parent is the reviewed prior source; any later routine commit with unchanged marker skips packaging. A later packaging attempt requires a newly reviewed marker+commit object and approval.
4. New CI builds **the exact SHA** (not a candidate ZIP reused from an earlier commit), all tests again, then produces three same-run artifacts; root verifies exact successful run and all artifact pins before actual lab lock. No deployment.

## Suggested append-only integrated CI steps (draft)

These are a proposal for the root-reviewed packaging commit, not executable in this branch.

~~~yaml
      - name: Produce reviewed G1+ lab-only runtime and static SQL
        id: g1_lab_package
        if: success() && github.repository == 'nakteachertranthuan-hash/itexam-new' && github.ref == 'refs/heads/refactor/technical-audit-next-integrated'
        shell: powershell
        run: |
          $ErrorActionPreference = 'Stop'
          $marker = 'tools/g1-route-producer-approval.json'
          if (-not (Test-Path -LiteralPath $marker)) { Write-Host 'No approved producer marker; skip.'; exit 0 }
          # Current commit must explicitly introduce/change the marker. A routine
          # later push retaining a prior marker must never republish an artifact.
          # The exact planned current SHA is reviewed/approved before ref update.
          $changed = @(& git diff-tree --no-commit-id --name-only -r HEAD^ HEAD)
          if ($LASTEXITCODE -ne 0) { throw 'Cannot verify current commit delta.' }
          if ($marker -cnotin $changed) { Write-Host 'No new producer marker; skip.'; exit 0 }
          $a = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json
          $head = (& git rev-parse HEAD).Trim()
          $parent = (& git rev-parse HEAD^).Trim()
          if ($head -cne $env:GITHUB_SHA -or $parent -cne $a.approved_parent_sha) { throw 'Wrong reviewed commit or parent.' }
          $expected = @(
            'tools/G1RouteLabPins.ps1','tools/G1RouteSchemaScripts.cs',
            'tools/New-G1RouteRuntimeOverlay.ps1','tools/New-G1RouteStaticSchema.ps1',
            'tools/g1-route-reviewed-migration-ids.txt',$marker,
            '.github/workflows/technical-audit-next-integrated.yml'
          )
          if ($changed.Count -ne $expected.Count -or @($changed | Where-Object { $_ -cnotin $expected }).Count -ne 0) { throw 'Packaging commit is not exact tooling-only delta.' }
          # Exact marker file properties reviewed; verify all four producer and ID
          # source blobs. Do not accept arbitrary paths from the marker.
          $pinnedFiles = $expected[0..4]
          foreach($path in $pinnedFiles) {
            $rec = @($a.source_blobs | Where-Object { $_.path -ceq $path })
            if ($rec.Count -ne 1 -or (& git rev-parse ("HEAD:"+$path)).Trim() -cne $rec[0].git_blob_sha) { throw 'Producer/ID source blob mismatch.' }
          }
          if (@($a.source_blobs).Count -ne 5) { throw 'Unexpected marker path.' }
          . .\tools\G1RouteLabPins.ps1
          $ids = @(Get-Content -LiteralPath $pinnedFiles[4] -Encoding UTF8)
          Assert-ITExamG1IdList $ids
          $idsPath = Join-Path $env:RUNNER_TEMP 'approved-g1-migration-ids.txt'
          if (Test-Path -LiteralPath $idsPath) { throw 'Expected fresh reviewed ID path.' }
          [IO.File]::WriteAllBytes($idsPath,[Text.Encoding]::UTF8.GetBytes(($ids -join [char]10)+[char]10))
          $idsSha = (Get-FileHash -LiteralPath $idsPath -Algorithm SHA256).Hash.ToLowerInvariant()
          if ($idsSha -cne $a.reviewed_ids_sha256) { throw 'Approved canonical ordered ID hash changed.' }
          $generatorSha = (Get-FileHash -LiteralPath ($pinnedFiles[1]) -Algorithm SHA256).Hash.ToLowerInvariant()
          $runtime = Join-Path $env:RUNNER_TEMP 'itexam-g1-lab-overlay'
          $schema = Join-Path $env:RUNNER_TEMP 'itexam-g1-lab-static-schema'
          & .\tools\New-G1RouteRuntimeOverlay.ps1 -ApprovedSourceSha $head -OutputDirectory $runtime
          $dllSha = (Get-FileHash -LiteralPath (Join-Path $runtime 'site-overlay\bin\itexam-v2.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
          & .\tools\New-G1RouteStaticSchema.ps1 -ApprovedSourceSha $head -ApprovedDllSha256 $dllSha -ApprovedGeneratorSha256 $generatorSha -ReviewedIdsPath $idsPath -ReviewedIdsSha256 $idsSha -RuntimeOverlayDirectory $runtime -OutputDirectory $schema
          "packaged=true" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
      - name: Publish exact lab-only runtime overlay
        if: steps.g1_lab_package.outputs.packaged == 'true'
        uses: actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02
        with:
          name: itexam-qa-overlay-g1
          path: ${{ runner.temp }}/itexam-g1-lab-overlay
          if-no-files-found: error
          retention-days: 7
      - name: Publish exact same-DLL review-only static schema
        if: steps.g1_lab_package.outputs.packaged == 'true'
        uses: actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02
        with:
          name: itexam-g1-static-schema
          path: ${{ runner.temp }}/itexam-g1-lab-static-schema
          if-no-files-found: error
          retention-days: 7
~~~

Checkout for this packaging commit must fetch depth **2** (parent commit verification) and use persist-credentials false. The existing integrated workflow may use a shallow checkout; include that reviewed change in the one workflow file. Preserve the existing exact pin checks for 43/44 and any explicitly reviewed later migration. No artifact generation before all tests/browser checks. These steps produce no deployment, no server config or credentials and no live IIS setup.

## After successful exact run

Use existing `itexam-next-integrated-nunit-results` artifact plus the two new artifact names from the **same successful run/attempt**. Verify all source/migration/manifest/file/ZIP hashes and byte counts, exact artifact IDs/digests, no private files, static SQL safety/compatibility, same runtime DLL provenance and NUnit totals+mandatory cases. Root then separately approves the explicit populated candidate lock and a finite one-user actual lab workflow; no lock before this review. The lab check must use the exact reviewed source/manifest/DLL/ZIP pins, explicit ordered 44/45 IDs (whatever the approved candidate actually contains), isolated loopback source marker and only synthetic SQL/IIS fixture. Do not include performance tiers, real Drive, production deploy or master merge.
