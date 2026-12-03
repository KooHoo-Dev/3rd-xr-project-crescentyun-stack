using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

namespace Potender
{
    /// <summary>
    /// 에디터 녹화용 마우스 · 키보드 컨트롤러 (Quest 없이 Play 모드에서 스크린샷 / GIF 촬영용).
    /// 씬 아무 오브젝트에 붙이면 됨. 실제 게임 로직(붓기 판정 · 흔들기 판정 · 소켓 서빙 · 투척)을 그대로 거치도록
    /// 물건을 '손 대신' 움직여 주는 방식이라, 화면에 나오는 연출이 실제 플레이와 같음.
    ///
    /// [카메라]  우클릭 드래그 = 둘러보기 · 우클릭 + WASD/QE = 이동 (Shift 빠르게) · 휠 = 줌(FOV) · Z = 카메라 초기화
    ///           (카메라 기울기(roll)는 항상 0 → 수평이 맞는 화면)
    /// [제조]    1~5 (누르고 있기) = 재료 병 → 쉐이커 붓기   · I = 얼음 +1   · L = 뚜껑 열기/닫기
    ///           Space (누르고 있기) = 쉐이커 흔들기       · G (누르고 있기) = 쉐이커 → 잔 따르기
    ///           M = 자동 제조 (지금 주문 / 습격 중엔 불꽃 포션: 얼음 → 붓기 → 뚜껑 → 흔들기 → 따르기 → 서빙)
    /// [서빙]    V = 잔에 주문 포션을 채워 손님 트레이에 올리기 (실제 서빙 연출)   · S = 즉시 서빙 (스킵)
    /// [습격]    R = 고블린 습격 시작   · T = 불꽃 포션 던지기   · K = 고블린 즉시 명중
    /// [진행]    Enter = 영업 시작 / 다시 하기   · E = 영업 종료(손님 퇴장 후 정산)   · Shift+E = 즉시 정산 창
    /// [기타]    F12 = 스크린샷 (프로젝트 폴더/Screenshots, 안내 UI 자동 숨김)   · F1 = 안내 UI 켜기/끄기
    /// </summary>
    public class PotenderRecordingController : MonoBehaviour
    {
        [Header("카메라")]
        [SerializeField] bool controlCamera = true;
        [Tooltip("Play 시작 시 카메라 높이가 이보다 낮으면 eyeHeight로 올림 (HMD 없이 바닥에 붙는 문제)")]
        [SerializeField] float minStartHeight = 1.0f;
        [SerializeField] float eyeHeight = 1.6f;
        [SerializeField] float lookSensitivity = 0.12f;
        [SerializeField] float moveSpeed = 0.8f;
        [SerializeField] Vector2 fovRange = new(25f, 90f);
        [Tooltip("(선택) 녹화 시작 카메라 위치. 비우면 씬의 XR 카메라 위치에서 시작")]
        [SerializeField] Transform cameraStart;

        [Header("에디터 녹화 환경 정리")]
        [Tooltip("XR Interaction Simulator(화면 왼쪽 아래 'Input Selection' UI)를 끔 — 키보드/마우스 입력을 가로채고 카메라·XR Origin을 움직임")]
        [SerializeField] bool disableXRSimulator = true;
        [Tooltip("카메라를 XR Origin에서 떼어 냄 — 이동(Locomotion)·스냅 턴이 카메라를 끌고 가지 않게")]
        [SerializeField] bool detachCamera = true;
        [Tooltip("바닥에 떠 있는 컨트롤러 / 손 모델 숨기기")]
        [SerializeField] bool hideControllers = true;

        [Header("붓기 연출")]
        [Tooltip("재료 병을 기울이는 각도 (병 pourAngle 70° + 50°에서 최대 양)")]
        [SerializeField] float bottleTilt = 115f;
        [Tooltip("쉐이커를 기울이는 각도 (쉐이커 pourAngle 95°)")]
        [SerializeField] float shakerTilt = 125f;
        [Tooltip("붓는 입구가 받는 쪽 입구보다 얼마나 위에 있을지 (m)")]
        [SerializeField] float pourHeight = 0.12f;
        [Tooltip("물줄기가 빗나가면 여기를 조금씩 조정 (m). +면 받는 쪽에서 더 멀리")]
        [SerializeField] float extraLead = 0f;
        [SerializeField] float moveTime = 0.35f;

        [Header("흔들기 연출")]
        [SerializeField] float shakeAmplitude = 0.11f;
        [SerializeField] float shakeFrequency = 3.2f;
        [SerializeField] float shakeLift = 0.25f;

        [Header("자동 제조")]
        [Tooltip("재료 2개 이상일 때 재료당 붓는 양 (쉐이커 용량 1 기준, 판정 최소 총량 0.3)")]
        [SerializeField] float amountPerIngredient = 0.2f;
        [Tooltip("단품(재료 1개)일 때 붓는 양")]
        [SerializeField] float amountSingle = 0.36f;

        [Header("안내 UI")]
        [SerializeField] bool showHelp = true;

        // ───────── 참조 ─────────
        Camera cam;
        Vector3 camStartPos; Quaternion camStartRot; float camStartFov;
        float yaw, pitch;

        MixingContainer shaker;
        XRSocketInteractor lidSocket;
        Transform lid;
        readonly List<IngredientBottle> bottles = new();

        bool busy, hideGui;
        string toast; float toastUntil;

        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        // ═════════════════════════ 초기화 ═════════════════════════
        IEnumerator Start()
        {
            yield return null; // 다른 컴포넌트 Awake/Start 이후

            if (disableXRSimulator) DisableSimulators();

            cam = Camera.main;
            if (cam && controlCamera)
            {
                Transform originRoot = cam.transform.root;
                if (hideControllers && originRoot != cam.transform) HideControllers(originRoot, cam.transform);
                if (detachCamera && cam.transform.parent) cam.transform.SetParent(null, true);
                if (cameraStart) cam.transform.SetPositionAndRotation(cameraStart.position, cameraStart.rotation);

                // HMD 없이 카메라를 직접 움직이기 위해 TrackedPoseDriver 끄기
                foreach (var b in cam.GetComponents<Behaviour>())
                    if (b && b.GetType().Name.Contains("TrackedPoseDriver")) b.enabled = false;

                var p = cam.transform.position;
                if (!cameraStart && p.y < originRoot.position.y + minStartHeight) cam.transform.position = new Vector3(p.x, originRoot.position.y + eyeHeight, p.z);
                var e = cam.transform.eulerAngles;
                yaw = e.y; pitch = NormalizeAngle(e.x);
                cam.transform.rotation = Quaternion.Euler(pitch, yaw, 0f);
                camStartPos = cam.transform.position; camStartRot = cam.transform.rotation; camStartFov = cam.fieldOfView;
            }

            shaker = FindAnyObjectByType<MixingContainer>();
            if (shaker)
            {
                lidSocket = shaker.GetComponentInChildren<XRSocketInteractor>(true);
                lid = FindLid();
            }

            bottles.Clear();
            bottles.AddRange(FindObjectsByType<IngredientBottle>(FindObjectsSortMode.None));
            // 카메라 기준 왼쪽 → 오른쪽 순서로 1~5 번호
            if (cam) bottles.Sort((a, b) => Vector3.Dot(a.transform.position, cam.transform.right)
                                            .CompareTo(Vector3.Dot(b.transform.position, cam.transform.right)));

            Toast(shaker ? "녹화 컨트롤러 준비 완료 (F1 = 안내)" : "⚠ 쉐이커(MixingContainer)를 못 찾음");
        }

        /// <summary>XR Interaction Simulator / XR Device Simulator 끄기 (Play 직후 자동 생성되는 경우 포함)</summary>
        void DisableSimulators()
        {
            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                if (!mb || mb == this) continue;
                string n = mb.GetType().Name;
                if (n.Contains("InteractionSimulator") || n.Contains("DeviceSimulator"))
                {
                    mb.gameObject.SetActive(false);
                    Debug.Log($"[Potender 녹화] {n} 끔 ({mb.gameObject.name})");
                }
            }
        }

        /// <summary>XR Origin 아래의 컨트롤러 · 손 오브젝트 숨기기 (카메라와 그 부모는 제외)</summary>
        static void HideControllers(Transform originRoot, Transform camT)
        {
            foreach (var t in originRoot.GetComponentsInChildren<Transform>(true))
            {
                if (t == originRoot || camT.IsChildOf(t) || t.IsChildOf(camT)) continue;
                string n = t.name.ToLowerInvariant();
                if (n.Contains("controller") || n.Contains("hand")) t.gameObject.SetActive(false);
            }
        }

        Transform FindLid()
        {
            if (lidSocket && lidSocket.hasSelection) return lidSocket.interactablesSelected[0].transform;
            // ReturnToHome.homeAnchor가 쉐이커 소켓인 오브젝트 = 뚜껑
            var f = typeof(ReturnToHome).GetField("homeAnchor", Priv);
            foreach (var r in FindObjectsByType<ReturnToHome>(FindObjectsSortMode.None))
            {
                var anchor = f?.GetValue(r) as Transform;
                if (anchor && shaker && anchor.IsChildOf(shaker.transform)) return r.transform;
            }
            var go = GameObject.Find("Lid") ?? GameObject.Find("Shaker_Lid");
            return go ? go.transform : null;
        }

        // ═════════════════════════ 입력 ═════════════════════════
        void Update()
        {
            if (disableXRSimulator && Time.timeSinceLevelLoad < 3f && Time.frameCount % 15 == 0) DisableSimulators();

            var kb = Keyboard.current;
            if (kb == null) return;
            bool shift = kb.leftShiftKey.isPressed || kb.rightShiftKey.isPressed;

            UpdateCamera(kb, shift);

            if (kb.f1Key.wasPressedThisFrame) showHelp = !showHelp;
            if (kb.f12Key.wasPressedThisFrame) StartCoroutine(Screenshot());

            // 우클릭 중엔 WASD가 카메라 이동이라 행동 키 무시
            if (Mouse.current != null && Mouse.current.rightButton.isPressed) return;

            var flow = GameFlow.Instance;

            // ── 진행 ──
            if (kb.enterKey.wasPressedThisFrame && flow)
            {
                if (flow.Current == GameFlow.State.Title) flow.StartGame();
                else if (flow.Current == GameFlow.State.Result) flow.Restart();
            }
            if (kb.eKey.wasPressedThisFrame) { if (shift) ShowResultNow(); else StartCoroutine(EndDay()); }

            // ── 서빙 / 습격 (busy와 무관) ──
            if (kb.sKey.wasPressedThisFrame) { if (flow) flow.DebugServeFirst(true); }
            if (kb.rKey.wasPressedThisFrame) { if (RaidEvent.Instance) RaidEvent.Instance.StartRaid(); else Toast("RaidEvent 없음"); }
            if (kb.kKey.wasPressedThisFrame && RaidEvent.Instance) RaidEvent.Instance.DebugHitGoblin();
            if (kb.tKey.wasPressedThisFrame) ThrowFirePotion();

            if (busy) return;

            // ── 제조 (한 번에 하나) ──
            for (int i = 0; i < 9 && i < bottles.Count; i++)
            {
                Key key = Key.Digit1 + i;
                if (kb[key].wasPressedThisFrame) { StartCoroutine(Run(PourBottle(bottles[i], () => kb[key].isPressed, -1f))); return; }
            }
            if (kb.iKey.wasPressedThisFrame) AddIce();
            if (kb.lKey.wasPressedThisFrame) StartCoroutine(Run(shaker && shaker.LidClosed ? OpenLid() : CloseLid()));
            if (kb.spaceKey.wasPressedThisFrame) StartCoroutine(Run(Shake(() => kb.spaceKey.isPressed)));
            if (kb.gKey.wasPressedThisFrame) StartCoroutine(Run(PourShakerToGlass(NearestGlass(shaker ? shaker.transform.position : Vector3.zero, false), () => kb.gKey.isPressed)));
            if (kb.vKey.wasPressedThisFrame) StartCoroutine(Run(ServeVisual(null)));
            if (kb.mKey.wasPressedThisFrame) StartCoroutine(Run(AutoMake()));
        }

        IEnumerator Run(IEnumerator routine)
        {
            busy = true;
            try { yield return routine; }
            finally { busy = false; }
        }

        // ═════════════════════════ 카메라 ═════════════════════════
        void UpdateCamera(Keyboard kb, bool shift)
        {
            if (!cam || !controlCamera) return;
            var mouse = Mouse.current;
            var t = cam.transform;

            if (mouse != null && mouse.rightButton.isPressed)
            {
                Vector2 d = mouse.delta.ReadValue() * lookSensitivity;
                yaw += d.x;
                pitch = Mathf.Clamp(pitch - d.y, -85f, 85f);

                Vector3 move = Vector3.zero;
                if (kb.wKey.isPressed) move += t.forward;
                if (kb.sKey.isPressed) move -= t.forward;
                if (kb.dKey.isPressed) move += t.right;
                if (kb.aKey.isPressed) move -= t.right;
                if (kb.eKey.isPressed) move += Vector3.up;
                if (kb.qKey.isPressed) move -= Vector3.up;
                t.position += move * (moveSpeed * (shift ? 3f : 1f) * Time.unscaledDeltaTime);
            }
            t.rotation = Quaternion.Euler(pitch, yaw, 0f); // roll 항상 0

            if (mouse != null)
            {
                float s = mouse.scroll.ReadValue().y;
                if (Mathf.Abs(s) > 0.01f) cam.fieldOfView = Mathf.Clamp(cam.fieldOfView - Mathf.Sign(s) * 2f, fovRange.x, fovRange.y);
            }

            if (kb.zKey.wasPressedThisFrame)
            {
                t.SetPositionAndRotation(camStartPos, camStartRot);
                var e = camStartRot.eulerAngles; yaw = e.y; pitch = NormalizeAngle(e.x);
                cam.fieldOfView = camStartFov;
            }
        }

        // ═════════════════════════ 붓기 ═════════════════════════
        /// <summary>재료 병 → 쉐이커. keepGoing이 false가 되거나 targetAmount(>0)만큼 들어가면 멈춤</summary>
        IEnumerator PourBottle(IngredientBottle bottle, Func<bool> keepGoing, float targetAmount)
        {
            if (!bottle || !shaker) yield break;
            if (shaker.LidClosed) { Toast("뚜껑이 닫혀 있음 (L)"); yield break; }

            var spout = GetPrivate<Transform>(bottle, "spout");
            float start = Amount(bottle.Ingredient);
            Func<bool> done = targetAmount > 0f
                ? () => Amount(bottle.Ingredient) >= start + targetAmount || shaker.Total >= shaker.Capacity - 0.01f
                : () => !keepGoing() || shaker.Total >= shaker.Capacity - 0.01f;

            yield return PourMotion(bottle.transform, spout, MouthPoint(shaker.transform), shaker.transform, bottleTilt, done, 8f);
        }

        /// <summary>쉐이커 → 잔 (실제 판정은 MixingContainer가 함: 성공이면 잔이 차고, 실패면 펑)</summary>
        IEnumerator PourShakerToGlass(ServingGlass glass, Func<bool> keepGoing)
        {
            if (!shaker || !glass) { Toast("잔을 못 찾음"); yield break; }
            if (shaker.LidClosed) yield return OpenLid();
            if (shaker.Total <= 0f) { Toast("쉐이커가 비어 있음"); yield break; }

            var spout = GetPrivate<Transform>(shaker, "spout");
            Func<bool> done = keepGoing != null
                ? () => !keepGoing() || shaker.Total <= 0.001f || glass.IsFull
                : () => shaker.Total <= 0.001f || glass.IsFull;

            yield return PourMotion(shaker.transform, spout, MouthPoint(glass.transform), glass.transform, shakerTilt, done, 8f);
        }

        /// <summary>
        /// 공통 붓기 동작: 들어 올림 → 받는 쪽 입구 위로 이동 → 기울이기(주둥이 위치 고정) → done까지 유지 → 되돌리기.
        /// 물줄기 판정은 실제 코드(PourUtil.Trace)가 하므로, 주둥이가 입구 위에 오도록 위치를 계산함.
        /// </summary>
        IEnumerator PourMotion(Transform pourer, Transform spout, Vector3 mouth, Transform receiver, float tilt, Func<bool> done, float maxTime)
        {
            if (!spout) spout = pourer;
            var hold = Hold(pourer);
            var holdReceiver = Hold(receiver);

            Vector3 side = Flat(mouth - pourer.position);
            if (side.sqrMagnitude < 1e-4f) side = cam ? Flat(cam.transform.right) : Vector3.right;
            side.Normalize();
            Vector3 axis = Vector3.Cross(Vector3.up, side);

            // 주둥이가 받는 쪽을 향하도록 yaw 맞추기 (쉐이커처럼 주둥이가 테두리 한쪽에 있을 때)
            Vector3 ls = pourer.InverseTransformPoint(spout.position); ls.y = 0f;
            Quaternion upright = ls.sqrMagnitude > 1e-6f
                ? Quaternion.LookRotation(side) * Quaternion.Inverse(Quaternion.LookRotation(ls.normalized))
                : Quaternion.LookRotation(Flat(pourer.forward).sqrMagnitude > 1e-4f ? Flat(pourer.forward) : Vector3.forward);

            Vector3 SpoutTarget(float t)
            {
                float lead = PredictLead(Mathf.Max(t, 90f)) + extraLead;
                return mouth + Vector3.up * pourHeight - side * lead;
            }
            void Place(float t, Vector3 spoutAt)
            {
                pourer.rotation = Quaternion.AngleAxis(t, axis) * upright;
                pourer.position = spoutAt - (spout.position - pourer.position);
            }

            // 1) 위로 들어 올리고 → 입구 위로 (다른 병을 쓰러뜨리지 않게 높이 이동)
            Vector3 p0 = pourer.position; Quaternion r0 = pourer.rotation;
            Vector3 above = p0 + Vector3.up * 0.25f;
            yield return Tween(moveTime * 0.7f, k => { pourer.position = Vector3.Lerp(p0, above, k); pourer.rotation = Quaternion.Slerp(r0, upright, k); });

            pourer.rotation = upright;
            Vector3 overMouth = SpoutTarget(0f) + Vector3.up * 0.15f - (spout.position - pourer.position);
            yield return Tween(moveTime, k => pourer.position = Vector3.Lerp(above, overMouth, Smooth(k)));

            // 2) 기울이기 — 주둥이 위치가 입구 위에 머물도록 매 프레임 위치 보정
            Vector3 spoutStart = spout.position;
            yield return Tween(0.5f, k =>
            {
                float t = Mathf.Lerp(0f, tilt, Smooth(k));
                Place(t, Vector3.Lerp(spoutStart, SpoutTarget(tilt), Smooth(k)));
            });

            // 3) 유지
            float timer = 0f;
            while (!done() && timer < maxTime)
            {
                timer += Time.deltaTime;
                Place(tilt + Mathf.Sin(Time.time * 2.3f) * 1.5f, SpoutTarget(tilt)); // 손으로 든 듯 살짝 흔들림
                yield return null;
            }

            // 4) 세우고 → 원래 자리로
            Vector3 sp = spout.position;
            yield return Tween(0.35f, k => Place(Mathf.Lerp(tilt, 0f, Smooth(k)), sp + Vector3.up * 0.08f * k));
            Vector3 p1 = pourer.position; Quaternion r1 = pourer.rotation;
            Vector3 aboveHome = p0 + Vector3.up * 0.25f;
            yield return Tween(moveTime, k => { pourer.position = Vector3.Lerp(p1, aboveHome, Smooth(k)); pourer.rotation = Quaternion.Slerp(r1, r0, k); });
            yield return Tween(moveTime * 0.7f, k => pourer.position = Vector3.Lerp(aboveHome, p0, Smooth(k)));
            pourer.SetPositionAndRotation(p0, r0);

            holdReceiver.Release();
            hold.Release();
        }

        /// <summary>PourFx 포물선 물줄기가 수평으로 얼마나 나아가는지 (주둥이 높이 pourHeight 기준)</summary>
        float PredictLead(float tiltDeg)
        {
            if (!PourFx.Arc || !PourFx.I) return 0f;
            float v = PourFx.I.exitSpeed;
            float th = tiltDeg * Mathf.Deg2Rad;
            float g = -Physics.gravity.y;
            float vy = v * Mathf.Cos(th);                 // 위(+) / 아래(-)
            float t = (vy + Mathf.Sqrt(vy * vy + 2f * g * pourHeight)) / g;
            return v * Mathf.Sin(th) * t;
        }

        Vector3 MouthPoint(Transform root)
        {
            var mouth = FindDeep(root, "MouthTrigger");
            if (mouth && mouth.TryGetComponent<Collider>(out var c)) return c.bounds.center;
            if (mouth) return mouth.position;
            var b = Bounds(root);
            return new Vector3(b.center.x, b.max.y, b.center.z);
        }

        float Amount(IngredientData ing) => shaker && ing && shaker.Contents.TryGetValue(ing, out var v) ? v : 0f;

        // ═════════════════════════ 얼음 / 뚜껑 ═════════════════════════
        void AddIce()
        {
            if (!shaker) return;
            if (shaker.LidClosed) { Toast("뚜껑이 닫혀 있어서 얼음이 안 들어감 (L)"); return; }
            if (shaker.AddIce()) Toast($"얼음 {shaker.IceCount}개");
        }

        IEnumerator OpenLid()
        {
            if (!shaker || !lidSocket) { Toast("뚜껑 소켓을 못 찾음"); yield break; }
            if (!lid) lid = FindLid();
            if (!lid) { Toast("뚜껑을 못 찾음"); yield break; }
            if (!shaker.LidClosed && !lidSocket.hasSelection) yield break;

            lidSocket.socketActive = false; // 소켓에서 빠짐 → OnLidDetached
            yield return null;

            var rb = lid.GetComponent<Rigidbody>();
            if (rb) { rb.isKinematic = true; }
            Vector3 p0 = lid.position; Quaternion r0 = lid.rotation;
            // 쉐이커 옆 (카메라 기준 오른쪽) 카운터 위에 내려놓기
            Vector3 right = cam ? Flat(cam.transform.right).normalized : Vector3.right;
            var b = Bounds(shaker.transform);
            Vector3 rest = new Vector3(shaker.transform.position.x, b.min.y + 0.02f, shaker.transform.position.z) + right * 0.16f;
            Vector3 up = p0 + Vector3.up * 0.12f;
            yield return Tween(0.25f, k => lid.position = Vector3.Lerp(p0, up, Smooth(k)));
            yield return Tween(0.35f, k => { lid.position = Vector3.Lerp(up, rest + Vector3.up * 0.05f, Smooth(k)); lid.rotation = Quaternion.Slerp(r0, Quaternion.Euler(0f, r0.eulerAngles.y, 0f), k); });
            if (rb) rb.isKinematic = false; // 카운터 위로 살짝 떨어져 자연스럽게 놓이게
        }

        IEnumerator CloseLid()
        {
            if (!shaker || !lidSocket) { Toast("뚜껑 소켓을 못 찾음"); yield break; }
            if (!lid) lid = FindLid();
            if (!lid || shaker.LidClosed) yield break;

            var attach = lidSocket.attachTransform ? lidSocket.attachTransform : lidSocket.transform;
            var rb = lid.GetComponent<Rigidbody>();
            if (rb) rb.isKinematic = true;
            Vector3 p0 = lid.position; Quaternion r0 = lid.rotation;
            Vector3 over = attach.position + Vector3.up * 0.12f;
            yield return Tween(0.3f, k => lid.position = Vector3.Lerp(p0, over, Smooth(k)));
            yield return Tween(0.25f, k => { lid.position = Vector3.Lerp(over, attach.position, Smooth(k)); lid.rotation = Quaternion.Slerp(r0, attach.rotation, k); });

            lidSocket.socketActive = true; // 소켓이 뚜껑을 잡음 → OnLidAttached
            float t = 0f;
            // 소켓 recycle delay(기본 1초) 대비 최대 2초 대기
            while (!shaker.LidClosed && t < 2f) { t += Time.deltaTime; lid.SetPositionAndRotation(attach.position, attach.rotation); yield return null; }
            if (!shaker.LidClosed) Toast("⚠ 뚜껑이 소켓에 안 붙음 — LidSocket 범위 확인");
        }

        // ═════════════════════════ 흔들기 ═════════════════════════
        IEnumerator Shake(Func<bool> keepGoing)
        {
            if (!shaker) yield break;
            if (!shaker.LidClosed) yield return CloseLid();
            if (shaker.Total <= 0f) { Toast("쉐이커가 비어 있음 — 재료를 먼저 넣으세요"); yield break; }

            var hold = Hold(shaker.transform);
            Vector3 p0 = shaker.transform.position; Quaternion r0 = shaker.transform.rotation;
            Vector3 toCam = cam ? Flat(cam.transform.position - p0).normalized : Vector3.back;
            Vector3 basePos = p0 + Vector3.up * shakeLift + toCam * 0.1f;
            Vector3 right = Vector3.Cross(Vector3.up, toCam);

            yield return Tween(0.3f, k => shaker.transform.position = Vector3.Lerp(p0, basePos, Smooth(k)));

            float t = 0f, ramp = 0f;
            while ((keepGoing == null || keepGoing()) && shaker.MixProgress < 1f && t < 10f)
            {
                t += Time.deltaTime;
                ramp = Mathf.Min(1f, ramp + Time.deltaTime * 4f);
                float w = t * shakeFrequency * Mathf.PI * 2f;
                Vector3 off = (Vector3.up * Mathf.Sin(w) + right * 0.35f * Mathf.Sin(w * 0.5f)) * shakeAmplitude * ramp;
                shaker.transform.SetPositionAndRotation(basePos + off, r0 * Quaternion.Euler(Mathf.Sin(w) * 12f * ramp, 0f, Mathf.Cos(w) * 6f * ramp));
                yield return null;
            }

            Vector3 p1 = shaker.transform.position; Quaternion r1 = shaker.transform.rotation;
            yield return Tween(0.35f, k => shaker.transform.SetPositionAndRotation(Vector3.Lerp(p1, p0, Smooth(k)), Quaternion.Slerp(r1, r0, k)));
            shaker.transform.SetPositionAndRotation(p0, r0);
            hold.Release();
        }

        // ═════════════════════════ 서빙 ═════════════════════════
        /// <summary>기다리는 손님의 트레이에 주문 포션 잔을 올려 실제 서빙 (glass가 null이면 자리 근처 잔을 채워서 사용)</summary>
        IEnumerator ServeVisual(ServingGlass glass)
        {
            var spot = FirstWaitingSpot();
            if (!spot) { Toast("기다리는 손님 없음"); yield break; }
            var socket = GetPrivate<XRSocketInteractor>(spot, "serveSocket");
            if (!socket) { Toast("서빙 트레이 소켓을 못 찾음 — S로 즉시 서빙"); yield break; }

            if (!glass)
            {
                glass = NearestGlass(socket.transform.position, true);
                if (!glass) { Toast("잔을 못 찾음"); yield break; }
                if (glass.Potion != spot.Current.Order) { glass.Clear(); glass.Receive(spot.Current.Order, 1f); }
                if (glass.Liquid) glass.Liquid.SnapToTarget();
            }

            var attach = socket.attachTransform ? socket.attachTransform : socket.transform;
            var rb = glass.GetComponent<Rigidbody>();
            bool wasKinematic = rb && rb.isKinematic;
            var home = glass.GetComponent<ReturnToHome>();
            if (home) home.enabled = false;
            if (rb) rb.isKinematic = true;

            Vector3 p0 = glass.transform.position; Quaternion r0 = glass.transform.rotation;
            Quaternion r1 = Quaternion.Euler(0f, r0.eulerAngles.y, 0f);
            Vector3 mid = Vector3.Lerp(p0, attach.position, 0.5f) + Vector3.up * 0.2f;
            yield return Tween(0.6f, k =>
            {
                float s = Smooth(k);
                Vector3 a = Vector3.Lerp(p0, mid, s), b = Vector3.Lerp(mid, attach.position + Vector3.up * 0.01f, s);
                glass.transform.SetPositionAndRotation(Vector3.Lerp(a, b, s), Quaternion.Slerp(r0, r1, s));
            });

            if (rb) rb.isKinematic = wasKinematic;
            if (home) home.enabled = true;
            yield return new WaitForSeconds(0.2f);
            if (!socket.hasSelection) Toast("⚠ 트레이 소켓이 잔을 안 잡음 — Interaction Layer(Glass) 확인");
        }

        CounterSpot FirstWaitingSpot()
        {
            foreach (var s in FindObjectsByType<CounterSpot>(FindObjectsSortMode.None))
                if (s.Current && s.Current.IsWaiting) return s;
            return null;
        }

        ServingGlass NearestGlass(Vector3 from, bool skipSelected)
        {
            ServingGlass best = null; float bd = float.MaxValue;
            foreach (var g in FindObjectsByType<ServingGlass>(FindObjectsSortMode.None))
            {
                if (skipSelected && g.TryGetComponent<UnityEngine.XR.Interaction.Toolkit.Interactables.XRGrabInteractable>(out var gi) && gi.isSelected) continue;
                float d = (g.transform.position - from).sqrMagnitude;
                if (d < bd) { bd = d; best = g; }
            }
            return best;
        }

        // ═════════════════════════ 습격 · 던지기 ═════════════════════════
        void ThrowFirePotion()
        {
            var raid = RaidEvent.Instance;
            if (!raid || !raid.ActiveGoblin) { Toast("고블린 없음 — R로 습격 시작"); return; }
            if (!raid.FirePotion) { Toast("RaidEvent의 firePotion이 비어 있음"); return; }

            // 카메라에서 가장 가까운 던질 수 있는 잔 (이미 불꽃 포션이 든 잔이 있으면 그 잔)
            PotionThrowable pick = null; float bd = float.MaxValue;
            foreach (var t in FindObjectsByType<PotionThrowable>(FindObjectsSortMode.None))
            {
                var g = t.GetComponent<ServingGlass>();
                if (t.TryGetComponent<UnityEngine.XR.Interaction.Toolkit.Interactables.XRGrabInteractable>(out var gi) && gi.isSelected) continue; // 트레이에 놓인 잔 제외
                float d = (t.transform.position - (cam ? cam.transform.position : Vector3.zero)).sqrMagnitude;
                if (g && g.Potion == raid.FirePotion) d -= 1000f;
                if (d < bd) { bd = d; pick = t; }
            }
            if (!pick) { Toast("PotionThrowable이 붙은 잔이 없음"); return; }

            Vector3 target = raid.ActiveGoblin.transform.position + Vector3.up * 0.9f;
            pick.DebugThrowAt(raid.FirePotion, target);
        }

        // ═════════════════════════ 자동 제조 ═════════════════════════
        IEnumerator AutoMake()
        {
            if (!shaker) yield break;
            var raid = RaidEvent.Instance;
            bool raidOn = raid && raid.ActiveGoblin && raid.FirePotion;
            var spot = FirstWaitingSpot();
            RecipeData recipe = raidOn ? raid.FirePotion : spot ? spot.Current.Order : null;
            if (!recipe) { Toast("만들 주문이 없음 (손님 대기 / 습격 중일 때)"); yield break; }
            Toast($"자동 제조: {recipe.potionName}");

            if (shaker.LidClosed) yield return OpenLid();
            if (shaker.Total > 0f || shaker.IceCount > 0) shaker.Clear();

            if (recipe.needsIce)
                for (int i = 0; i < 2; i++) { AddIce(); yield return new WaitForSeconds(0.35f); }

            float amount = recipe.ingredients.Count <= 1 ? amountSingle : amountPerIngredient;
            foreach (var ri in recipe.ingredients)
            {
                var bottle = bottles.Find(b => b && b.Ingredient == ri.ingredient);
                if (!bottle) { Toast($"⚠ {ri.ingredient?.displayName} 병 없음"); yield break; }
                yield return PourBottle(bottle, null, amount);
                yield return new WaitForSeconds(0.15f);
            }

            yield return CloseLid();
            yield return new WaitForSeconds(0.2f);
            yield return Shake(null);
            yield return new WaitForSeconds(0.9f); // 완성 팝업 보여 주기

            Vector3 near = raidOn ? (cam ? cam.transform.position : shaker.transform.position)
                                  : (GetPrivate<XRSocketInteractor>(spot, "serveSocket")?.transform.position ?? spot.transform.position);
            var glass = NearestGlass(near, true);
            if (glass && glass.Potion) glass.Clear();
            yield return PourShakerToGlass(glass, null);
            yield return CloseLid();

            if (!raidOn && glass && glass.Potion == recipe && spot && spot.Current && spot.Current.IsWaiting)
            {
                yield return new WaitForSeconds(0.3f);
                yield return ServeVisual(glass);
            }
            else if (raidOn) Toast("불꽃 포션 완성 — T로 던지기");
        }

        // ═════════════════════════ 게임 진행 ═════════════════════════
        IEnumerator EndDay()
        {
            var flow = GameFlow.Instance;
            if (!flow) yield break;
            if (flow.Current == GameFlow.State.Title) flow.StartGame();
            if (flow.Current == GameFlow.State.Open) flow.DebugSkipTime(flow.TimeLeft + 1f);

            float t = 0f;
            while (flow && flow.Current == GameFlow.State.Open && t < 2f) { t += Time.deltaTime; yield return null; }
            // 마감 대기시간(closingGrace)을 건너뛰어 남은 손님을 바로 퇴장시킴
            if (flow && flow.Current == GameFlow.State.Closing) SetPrivate(flow, "stateTimer", 0.01f);
        }

        void ShowResultNow()
        {
            var flow = GameFlow.Instance;
            if (!flow) return;
            if (flow.Current == GameFlow.State.Title) flow.StartGame();
            typeof(GameFlow).GetMethod("ShowResult", Priv)?.Invoke(flow, null);
        }

        // ═════════════════════════ 스크린샷 ═════════════════════════
        IEnumerator Screenshot()
        {
            hideGui = true;
            yield return null;
            yield return new WaitForEndOfFrame();
            string dir = Path.Combine(Application.dataPath, "..", "Screenshots");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"Potender_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            ScreenCapture.CaptureScreenshot(path);
            yield return null; yield return null;
            hideGui = false;
            Toast($"스크린샷 저장: Screenshots/{Path.GetFileName(path)}");
        }

        // ═════════════════════════ 안내 UI ═════════════════════════
        GUIStyle box;
        void OnGUI()
        {
            if (hideGui) return;
            box ??= new GUIStyle(GUI.skin.box) { alignment = TextAnchor.UpperLeft, fontSize = 13, richText = true, wordWrap = true };

            if (showHelp)
            {
                string bottleList = "";
                for (int i = 0; i < bottles.Count && i < 9; i++)
                    if (bottles[i] && bottles[i].Ingredient) bottleList += $"{i + 1}={bottles[i].Ingredient.displayName}  ";

                string state = shaker
                    ? $"쉐이커: {shaker.Total:0.00}/{shaker.Capacity:0.#} · 얼음 {shaker.IceCount} · 뚜껑 {(shaker.LidClosed ? "닫힘" : "열림")} · 섞기 {shaker.MixProgress * 100f:0}%"
                    : "쉐이커 없음";

                GUI.Box(new Rect(10, 10, 440, 300),
                    "<b>Potender 녹화 컨트롤러</b>  (F1 숨기기)\n" +
                    "<b>카메라</b>  우클릭 드래그 회전 · 우클릭+WASD/QE 이동 · 휠 줌 · Z 초기화\n" +
                    $"<b>붓기</b>  1~{Mathf.Min(9, bottles.Count)} 누르고 있기 → 쉐이커\n   {bottleList}\n" +
                    "<b>제조</b>  I 얼음 · L 뚜껑 · Space 흔들기(누르고) · G 잔에 따르기(누르고)\n" +
                    "<b>자동</b>  M 지금 주문 자동 제조 + 서빙 (습격 중엔 불꽃 포션)\n" +
                    "<b>서빙</b>  V 트레이에 올려 서빙 · S 즉시 서빙(스킵)\n" +
                    "<b>습격</b>  R 습격 시작 · T 불꽃 포션 던지기 · K 즉시 명중\n" +
                    "<b>진행</b>  Enter 시작/다시 · E 영업 종료 · Shift+E 즉시 정산\n" +
                    "<b>촬영</b>  F12 스크린샷 (이 창은 자동으로 숨김)\n\n" +
                    state + (busy ? "\n<color=#FFD54A>동작 중…</color>" : ""), box);
            }

            if (!string.IsNullOrEmpty(toast) && Time.unscaledTime < toastUntil && showHelp)
                GUI.Box(new Rect(10, 318, 440, 26), toast, box);
        }

        void Toast(string msg)
        {
            toast = msg; toastUntil = Time.unscaledTime + 3f;
            Debug.Log("[Potender 녹화] " + msg);
        }

        // ═════════════════════════ 유틸 ═════════════════════════
        /// <summary>애니메이션 동안 물리 · 제자리 복귀를 끄고, 끝나면 원래대로</summary>
        struct Holder
        {
            public Rigidbody rb; public bool wasKinematic; public ReturnToHome home; public bool homeWasEnabled;
            public void Release()
            {
                if (rb)
                {
                    rb.isKinematic = wasKinematic;
                    if (!rb.isKinematic) { rb.linearVelocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                }
                if (home) home.enabled = homeWasEnabled;
            }
        }

        static Holder Hold(Transform t)
        {
            var h = new Holder();
            if (!t) return h;
            h.rb = t.GetComponent<Rigidbody>();
            if (h.rb) { h.wasKinematic = h.rb.isKinematic; h.rb.isKinematic = true; }
            h.home = t.GetComponent<ReturnToHome>();
            if (h.home) { h.homeWasEnabled = h.home.enabled; h.home.enabled = false; }
            return h;
        }

        static IEnumerator Tween(float duration, Action<float> step)
        {
            float t = 0f;
            while (t < duration) { t += Time.deltaTime; step(Mathf.Clamp01(t / duration)); yield return null; }
            step(1f);
        }

        static float Smooth(float k) => k * k * (3f - 2f * k);
        static Vector3 Flat(Vector3 v) { v.y = 0f; return v; }
        static float NormalizeAngle(float a) => a > 180f ? a - 360f : a;

        static Transform FindDeep(Transform root, string name)
        {
            if (!root) return null;
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                if (t.name == name) return t;
            return null;
        }

        static Bounds Bounds(Transform root)
        {
            var rs = root.GetComponentsInChildren<Renderer>();
            if (rs.Length == 0) return new Bounds(root.position, Vector3.one * 0.1f);
            var b = rs[0].bounds;
            foreach (var r in rs) b.Encapsulate(r.bounds);
            return b;
        }

        static T GetPrivate<T>(object o, string field) where T : class
        {
            if (o == null) return null;
            for (var type = o.GetType(); type != null; type = type.BaseType)
            {
                var f = type.GetField(field, Priv);
                if (f != null) return f.GetValue(o) as T;
            }
            return null;
        }

        static void SetPrivate(object o, string field, object value)
        {
            var f = o?.GetType().GetField(field, Priv);
            if (f != null) f.SetValue(o, value);
        }
    }
}