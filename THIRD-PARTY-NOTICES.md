# Third-party notices

Verbara.Sdk is licensed under the MIT License (see `LICENSE`). It includes material from the third-party works listed
below, each under its own license. Every package built from this repository carries this file, `LICENSE` and `NOTICE`.

## asterisk-java 3.42.0

- **Source:** <https://github.com/asterisk-java/asterisk-java>, tag `3.42.0`
- **License:** Apache License, Version 2.0 (full text below)
- **What Verbara.Sdk takes from it:** the AMI action and event types in `Verbara.Sdk.Ami` (`Actions/` and `Events/`)
  were generated from asterisk-java's `org.asteriskjava.manager.action` and `org.asteriskjava.manager.event` classes
  and have been maintained by hand since. They were translated from Java to C# and changed; they are not copies of the
  original files.
- **Copyright notices carried by the original files:**

```text
Copyright 2004-2006 Stefan Reuter
Copyright 2004-2007 Stefan Reuter and others
Copyright 2004-2008 Stefan Reuter
Copyright 2012 Stefan Reuter
Copyright 2004-2022 Asterisk-Java contributors
Copyright 2009 Sebastian
Copyright 2018 Sean Bright
Copyright 2018 CallShaper, LLC
Copyright 2018 IPerity BV
Copyright 2019 Richie Chauhan
Copyright 2023 Hector Espert
```

asterisk-java ships no `NOTICE` file.

## smart-turn v3.2 (CPU) model

- **Source:** <https://huggingface.co/pipecat-ai/smart-turn-v3>, file `smart-turn-v3.2-cpu.onnx`
- **License:** BSD 2-Clause License (full text below)
- **What Verbara.Sdk takes from it:** the model file, embedded unchanged as a resource of
  `Verbara.Sdk.VoiceAi.TurnDetection`.

## Repository-only material (not shipped in any package)

This section describes content of the source repository, not of any package. The `contracts/` directory holds
copies of API contracts that providers publish, used by tests and CI checks to compare the SDK's provider models
with what each provider documents. Each copy stays under its publisher's licence, with a copy of that licence beside
it; none of it is licensed under this project's MIT License, and no package built from this repository contains
it (CI inspects every package for it).

- **Deepgram API specifications** — `contracts/deepgram/asyncapi.yml`
  - **Source:** <https://github.com/deepgram/deepgram-api-specs>, file `asyncapi.yml` at commit
    `0ccc6f4680b3fe5b8f9002be6a78cd50e5b32116`
  - **License:** Creative Commons Attribution 4.0 International (CC BY 4.0),
    <https://creativecommons.org/licenses/by/4.0/>; copy in `contracts/deepgram/LICENSE`
  - **Attribution:** Deepgram API specifications by Deepgram, licensed under CC BY 4.0.
  - **Changes:** `asyncapi.yml` is unmodified. `contracts/deepgram/normalized.json` is adapted from it: documentation
    annotations removed, keys sorted, re-encoded as JSON.
- **Speechmatics realtime API specification** — `contracts/speechmatics-stt/realtime.yaml`
  - **Source:** <https://github.com/speechmatics/docs>, file `spec/realtime.yaml` at commit
    `517cdf9a215281bf48f4621e4bde33713d6a23fc`
  - **License:** MIT License, `Copyright © 2025 Speechmatics Limited`; copy in `contracts/speechmatics-stt/LICENSE`
  - **Changes:** `realtime.yaml` is unmodified. `contracts/speechmatics-stt/normalized.json` is adapted from it:
    documentation annotations removed, keys sorted, re-encoded as JSON.
- **Google Cloud Speech-to-Text v1 Discovery document** — `contracts/google-stt/speech.v1.json`
  - **Source:** <https://github.com/googleapis/discovery-artifact-manager>, file `discoveries/speech.v1.json` at commit
    `40a6c833f32972556b52c9d2af3be1b8612b229e`
  - **License:** Apache License, Version 2.0; copy in `contracts/google-stt/LICENSE`. The upstream repository
    ships no `NOTICE` file at that commit.
  - **Changes:** `speech.v1.json` is unmodified. `contracts/google-stt/normalized.json` is adapted from it:
    documentation annotations removed, keys sorted, re-encoded as JSON.
- **OpenAI OpenAPI specification (extract)** — `contracts/openai/openapi-realtime.json`
  - **Source:** <https://github.com/openai/openai-openapi>, file `openapi.yaml` at commit
    `5532232eae061f5d8096fa347f98beae8b043082`
  - **License:** MIT License, `Copyright (c) OpenAI (https://openai.com)`; copy in `contracts/openai/LICENSE`
  - **Changes:** an extract: only the Realtime client and server events, the transcription response and the schemas
    they reference, re-encoded from YAML to JSON. `contracts/openai/normalized.json` is adapted from that extract:
    documentation annotations removed, keys sorted, re-encoded as JSON.
- **Azure OpenAI inference API specification, api-version 2024-02-01** — `contracts/azure-openai-whisper/inference.json`
  - **Source:** <https://github.com/Azure/azure-rest-api-specs>, file
    `specification/cognitiveservices/data-plane/OpenAIInference/stable/2024-02-01/inference.json` at commit
    `be93aca8c35ada896dd7fd6c7f65b1a9f766e84c`
  - **License:** MIT License, `Copyright (c) 2017 Microsoft`; copy in `contracts/azure-openai-whisper/LICENSE`
  - **Changes:** `inference.json` is unmodified. `contracts/azure-openai-whisper/normalized.json` is adapted from
    it: documentation annotations removed, keys sorted, re-encoded as JSON.

## License texts

### BSD 2-Clause License (smart-turn)

```text
BSD 2-Clause License

Copyright (c) 2024–2025, Daily

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### Apache License, Version 2.0 (asterisk-java)

```text

                                 Apache License
                           Version 2.0, January 2004
                        http://www.apache.org/licenses/

   TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION

   1. Definitions.

      "License" shall mean the terms and conditions for use, reproduction,
      and distribution as defined by Sections 1 through 9 of this document.

      "Licensor" shall mean the copyright owner or entity authorized by
      the copyright owner that is granting the License.

      "Legal Entity" shall mean the union of the acting entity and all
      other entities that control, are controlled by, or are under common
      control with that entity. For the purposes of this definition,
      "control" means (i) the power, direct or indirect, to cause the
      direction or management of such entity, whether by contract or
      otherwise, or (ii) ownership of fifty percent (50%) or more of the
      outstanding shares, or (iii) beneficial ownership of such entity.

      "You" (or "Your") shall mean an individual or Legal Entity
      exercising permissions granted by this License.

      "Source" form shall mean the preferred form for making modifications,
      including but not limited to software source code, documentation
      source, and configuration files.

      "Object" form shall mean any form resulting from mechanical
      transformation or translation of a Source form, including but
      not limited to compiled object code, generated documentation,
      and conversions to other media types.

      "Work" shall mean the work of authorship, whether in Source or
      Object form, made available under the License, as indicated by a
      copyright notice that is included in or attached to the work
      (an example is provided in the Appendix below).

      "Derivative Works" shall mean any work, whether in Source or Object
      form, that is based on (or derived from) the Work and for which the
      editorial revisions, annotations, elaborations, or other modifications
      represent, as a whole, an original work of authorship. For the purposes
      of this License, Derivative Works shall not include works that remain
      separable from, or merely link (or bind by name) to the interfaces of,
      the Work and Derivative Works thereof.

      "Contribution" shall mean any work of authorship, including
      the original version of the Work and any modifications or additions
      to that Work or Derivative Works thereof, that is intentionally
      submitted to Licensor for inclusion in the Work by the copyright owner
      or by an individual or Legal Entity authorized to submit on behalf of
      the copyright owner. For the purposes of this definition, "submitted"
      means any form of electronic, verbal, or written communication sent
      to the Licensor or its representatives, including but not limited to
      communication on electronic mailing lists, source code control systems,
      and issue tracking systems that are managed by, or on behalf of, the
      Licensor for the purpose of discussing and improving the Work, but
      excluding communication that is conspicuously marked or otherwise
      designated in writing by the copyright owner as "Not a Contribution."

      "Contributor" shall mean Licensor and any individual or Legal Entity
      on behalf of whom a Contribution has been received by Licensor and
      subsequently incorporated within the Work.

   2. Grant of Copyright License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      copyright license to reproduce, prepare Derivative Works of,
      publicly display, publicly perform, sublicense, and distribute the
      Work and such Derivative Works in Source or Object form.

   3. Grant of Patent License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      (except as stated in this section) patent license to make, have made,
      use, offer to sell, sell, import, and otherwise transfer the Work,
      where such license applies only to those patent claims licensable
      by such Contributor that are necessarily infringed by their
      Contribution(s) alone or by combination of their Contribution(s)
      with the Work to which such Contribution(s) was submitted. If You
      institute patent litigation against any entity (including a
      cross-claim or counterclaim in a lawsuit) alleging that the Work
      or a Contribution incorporated within the Work constitutes direct
      or contributory patent infringement, then any patent licenses
      granted to You under this License for that Work shall terminate
      as of the date such litigation is filed.

   4. Redistribution. You may reproduce and distribute copies of the
      Work or Derivative Works thereof in any medium, with or without
      modifications, and in Source or Object form, provided that You
      meet the following conditions:

      (a) You must give any other recipients of the Work or
          Derivative Works a copy of this License; and

      (b) You must cause any modified files to carry prominent notices
          stating that You changed the files; and

      (c) You must retain, in the Source form of any Derivative Works
          that You distribute, all copyright, patent, trademark, and
          attribution notices from the Source form of the Work,
          excluding those notices that do not pertain to any part of
          the Derivative Works; and

      (d) If the Work includes a "NOTICE" text file as part of its
          distribution, then any Derivative Works that You distribute must
          include a readable copy of the attribution notices contained
          within such NOTICE file, excluding those notices that do not
          pertain to any part of the Derivative Works, in at least one
          of the following places: within a NOTICE text file distributed
          as part of the Derivative Works; within the Source form or
          documentation, if provided along with the Derivative Works; or,
          within a display generated by the Derivative Works, if and
          wherever such third-party notices normally appear. The contents
          of the NOTICE file are for informational purposes only and
          do not modify the License. You may add Your own attribution
          notices within Derivative Works that You distribute, alongside
          or as an addendum to the NOTICE text from the Work, provided
          that such additional attribution notices cannot be construed
          as modifying the License.

      You may add Your own copyright statement to Your modifications and
      may provide additional or different license terms and conditions
      for use, reproduction, or distribution of Your modifications, or
      for any such Derivative Works as a whole, provided Your use,
      reproduction, and distribution of the Work otherwise complies with
      the conditions stated in this License.

   5. Submission of Contributions. Unless You explicitly state otherwise,
      any Contribution intentionally submitted for inclusion in the Work
      by You to the Licensor shall be under the terms and conditions of
      this License, without any additional terms or conditions.
      Notwithstanding the above, nothing herein shall supersede or modify
      the terms of any separate license agreement you may have executed
      with Licensor regarding such Contributions.

   6. Trademarks. This License does not grant permission to use the trade
      names, trademarks, service marks, or product names of the Licensor,
      except as required for reasonable and customary use in describing the
      origin of the Work and reproducing the content of the NOTICE file.

   7. Disclaimer of Warranty. Unless required by applicable law or
      agreed to in writing, Licensor provides the Work (and each
      Contributor provides its Contributions) on an "AS IS" BASIS,
      WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or
      implied, including, without limitation, any warranties or conditions
      of TITLE, NON-INFRINGEMENT, MERCHANTABILITY, or FITNESS FOR A
      PARTICULAR PURPOSE. You are solely responsible for determining the
      appropriateness of using or redistributing the Work and assume any
      risks associated with Your exercise of permissions under this License.

   8. Limitation of Liability. In no event and under no legal theory,
      whether in tort (including negligence), contract, or otherwise,
      unless required by applicable law (such as deliberate and grossly
      negligent acts) or agreed to in writing, shall any Contributor be
      liable to You for damages, including any direct, indirect, special,
      incidental, or consequential damages of any character arising as a
      result of this License or out of the use or inability to use the
      Work (including but not limited to damages for loss of goodwill,
      work stoppage, computer failure or malfunction, or any and all
      other commercial damages or losses), even if such Contributor
      has been advised of the possibility of such damages.

   9. Accepting Warranty or Additional Liability. While redistributing
      the Work or Derivative Works thereof, You may choose to offer,
      and charge a fee for, acceptance of support, warranty, indemnity,
      or other liability obligations and/or rights consistent with this
      License. However, in accepting such obligations, You may act only
      on Your own behalf and on Your sole responsibility, not on behalf
      of any other Contributor, and only if You agree to indemnify,
      defend, and hold each Contributor harmless for any liability
      incurred by, or claims asserted against, such Contributor by reason
      of your accepting any such warranty or additional liability.

   END OF TERMS AND CONDITIONS

   APPENDIX: How to apply the Apache License to your work.

      To apply the Apache License to your work, attach the following
      boilerplate notice, with the fields enclosed by brackets "[]"
      replaced with your own identifying information. (Don't include
      the brackets!)  The text should be enclosed in the appropriate
      comment syntax for the file format. We also recommend that a
      file or class name and description of purpose be included on the
      same "printed page" as the copyright notice for easier
      identification within third-party archives.

   Copyright [yyyy] [name of copyright owner]

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
```
