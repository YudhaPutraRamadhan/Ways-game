using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace TrafficChaos.Gameplay
{
    public enum VehicleType
    {
        Motorcycle,
        Car,
        Truck,
        Ambulance
    }

    /// <summary>
    /// Mengendalikan pergerakan kendaraan (Motor, Mobil, Truk), antrean adaptif, timer kesabaran, lampu sein, dan tabrakan.
    /// </summary>
    [RequireComponent(typeof(Rigidbody2D), typeof(BoxCollider2D))]
    public class CarController : MonoBehaviour
    {
        [Header("Vehicle Settings")]
        [SerializeField] private VehicleType _vehicleType = VehicleType.Car;
        [SerializeField] private float _moveSpeed = 3.3f;
        [SerializeField] private float _turnSpeed = 12f;
        [SerializeField] private float _waypointReachThreshold = 0.15f;
        [SerializeField] private int _scoreValue = 1;

        [Header("Patience Settings")]
        [SerializeField] private float _maxPatienceSeconds = 12f;
        [SerializeField] [Range(0.1f, 0.9f)] private float _honkThresholdRatio = 0.40f;

        [Header("Queue & Stop Detection")]
        [SerializeField] private float _frontSensorDistance = 1.0f;
        [SerializeField] private float _safeStopDistance = 0.38f;
        [SerializeField] private TrafficRoute _assignedRoute;

        [Header("Visual References")]
        [SerializeField] private SpriteRenderer _bodyRenderer;
        [SerializeField] private GameObject _patienceBarRoot;
        [SerializeField] private Transform _patienceFillTransform;
        [SerializeField] private SpriteRenderer _patienceFillRenderer;
        [SerializeField] private SpriteRenderer _leftSignalRenderer;
        [SerializeField] private SpriteRenderer _rightSignalRenderer;

        public static event Action<CarController> OnAnyVehicleCrashed;
        public static event Action<CarController> OnAnyVehicleHonked;
        public static event Action<CarController> OnAnyVehiclePatienceExpired;
        public static event Action<CarController> OnAnyAmbulanceSpawned;

        private Rigidbody2D _rb;
        private BoxCollider2D _bodyCollider;

        private IReadOnlyList<Transform> _waypoints;
        private int _currentWaypointIndex;
        private StopZone _activeStopZone;
        private bool _isStopped;
        private bool _isDisposed;

        private float _remainingPatience;
        private bool _hasHonked;
        private Color _defaultBodyColor = Color.white;
        private TurnIntent _turnIntent = TurnIntent.Straight;

        private Coroutine _patienceCoroutine;
        private Coroutine _signalCoroutine;
        private Coroutine _sirenCoroutine;
        private SpriteRenderer _leftSirenRenderer;
        private SpriteRenderer _rightSirenRenderer;
        private Transform _visualPivot;
        private readonly List<Collider2D> _ignoredOvertakeColliders = new List<Collider2D>();

        public VehicleType Type => _vehicleType;
        public float MoveSpeed => _moveSpeed;
        public int ScoreValue => _scoreValue;
        public Collider2D BodyCollider => _bodyCollider;
        public bool IsPriorityAmbulance { get; private set; }
        public bool IsDisposed => _isDisposed;
        public bool IsWaitingAtStopOrQueue => _isStopped;

        private void Awake()
        {
            _rb = GetComponent<Rigidbody2D>();
            _bodyCollider = GetComponent<BoxCollider2D>();

            _rb.gravityScale = 0f;
            _rb.freezeRotation = true;

            if (_bodyRenderer != null)
            {
                _defaultBodyColor = _bodyRenderer.color;
            }

            _remainingPatience = _maxPatienceSeconds;
            UpdatePatienceVisual(showBar: false);
            SetSignalsVisible(false, false);

            if (_assignedRoute != null)
            {
                AssignRoute(_assignedRoute);
            }
        }

        private void Start()
        {
            _patienceCoroutine = StartCoroutine(PatienceRoutine());
            if (_turnIntent != TurnIntent.Straight)
            {
                _signalCoroutine = StartCoroutine(TurnSignalBlinkRoutine());
            }

            if (IsPriorityAmbulance)
            {
                _sirenCoroutine = StartCoroutine(SirenBlinkRoutine());
                OnAnyAmbulanceSpawned?.Invoke(this);
            }
        }

        private void OnDisable()
        {
            RestoreAllOvertakeCollisions();
            StopAllCoroutines();
            _patienceCoroutine = null;
            _signalCoroutine = null;
            _sirenCoroutine = null;
        }

        /// <summary>
        /// Mengubah kendaraan hasil spawn menjadi Ambulans Prioritas (terobos lampu merah, salip kendaraan searah, sirine).
        /// </summary>
        public void ActivateAmbulanceMode()
        {
            _vehicleType = VehicleType.Ambulance;
            IsPriorityAmbulance = true;
            gameObject.name = "Ambulans";

            _moveSpeed = 4.35f;
            _frontSensorDistance = 1.45f;
            _maxPatienceSeconds = 9.0f;
            _remainingPatience = _maxPatienceSeconds;
            _scoreValue = 3;

            EnsureVisualPivot();

            Transform outlineTransform = _visualPivot != null ? _visualPivot.Find("Outline") : transform.Find("Outline");
            if (outlineTransform != null && outlineTransform.TryGetComponent<SpriteRenderer>(out SpriteRenderer outlineSr))
            {
                outlineSr.color = new Color(0.95f, 0.14f, 0.14f, 1f);
            }

            if (_bodyRenderer != null)
            {
                _bodyRenderer.color = Color.white;
                _defaultBodyColor = Color.white;
                CreateSirenLights(_bodyRenderer.sprite);
            }
        }

        public void AssignRoute(TrafficRoute route)
        {
            _assignedRoute = route;
            if (route == null)
            {
                _waypoints = null;
                _turnIntent = TurnIntent.Straight;
                return;
            }

            if (route.Waypoints.Count == 0)
            {
                route.CollectChildWaypoints();
            }

            _waypoints = route.Waypoints;
            _currentWaypointIndex = 0;
            _turnIntent = route.Intent;
        }

        public void MarkExited()
        {
            _isDisposed = true;
            _isStopped = false;
            _rb.linearVelocity = Vector2.zero;
            if (_bodyCollider != null)
            {
                _bodyCollider.enabled = false;
            }
        }

        private void FixedUpdate()
        {
            if (_isDisposed)
            {
                _rb.linearVelocity = Vector2.zero;
                return;
            }

            if (ShouldStopForRedLight())
            {
                _isStopped = true;
                _rb.linearVelocity = Vector2.zero;
                return;
            }

            float targetSpeed = _moveSpeed;
            if (IsPriorityAmbulance)
            {
                CleanupPassedOvertakes();
            }

            if (TryGetVehicleAhead(out CarController aheadCar, out float aheadDistance))
            {
                if (IsPriorityAmbulance)
                {
                    // Ambulans hanya menyalip kendaraan searah lurus di lajur yang sama persis
                    IgnoreVehicleForOvertake(aheadCar.BodyCollider);
                }
                else
                {
                    // Berhenti rapat jika kendaraan depan berhenti atau jaraknya sudah terlalu dekat
                    if (aheadCar.IsWaitingAtStopOrQueue || aheadDistance <= _safeStopDistance)
                    {
                        _isStopped = true;
                        _rb.linearVelocity = Vector2.zero;
                        return;
                    }

                    // Sesuaikan kecepatan (misal Motor di belakang Truk yang sedang berjalan) agar tidak menabrak
                    targetSpeed = Mathf.Min(_moveSpeed, aheadCar.MoveSpeed * 0.92f);
                }
            }

            if (IsPriorityAmbulance)
            {
                UpdateOvertakeVisualOffset();
            }

            _isStopped = false;
            MoveAlongWaypoints(targetSpeed);
        }

        private void MoveAlongWaypoints(float currentSpeed)
        {
            if (_waypoints == null || _currentWaypointIndex >= _waypoints.Count)
            {
                _rb.linearVelocity = (Vector2)transform.right * currentSpeed;
                return;
            }

            Vector2 currentPos = _rb.position;
            Vector2 targetPos = _waypoints[_currentWaypointIndex].position;
            Vector2 toTarget = targetPos - currentPos;

            if (toTarget.sqrMagnitude <= _waypointReachThreshold * _waypointReachThreshold)
            {
                _currentWaypointIndex++;
                if (_currentWaypointIndex >= _waypoints.Count)
                {
                    _rb.linearVelocity = (Vector2)transform.right * currentSpeed;
                    return;
                }

                targetPos = _waypoints[_currentWaypointIndex].position;
                toTarget = targetPos - currentPos;
            }

            Vector2 moveDir = toTarget.normalized;
            float targetAngle = Mathf.Atan2(moveDir.y, moveDir.x) * Mathf.Rad2Deg;
            float smoothedAngle = Mathf.LerpAngle(_rb.rotation, targetAngle, _turnSpeed * Time.fixedDeltaTime);

            _rb.MoveRotation(smoothedAngle);
            _rb.linearVelocity = moveDir * currentSpeed;
        }

        private bool ShouldStopForRedLight()
        {
            if (IsPriorityAmbulance)
            {
                return false;
            }

            return _activeStopZone != null && !_activeStopZone.IsGreen;
        }

        private bool TryGetVehicleAhead(out CarController closestCar, out float closestDistance)
        {
            closestCar = null;
            closestDistance = float.MaxValue;

            float halfLength = (_bodyCollider.size.x * Mathf.Abs(transform.localScale.x)) * 0.5f;
            float bumperHalfWidth = (_bodyCollider.size.y * Mathf.Abs(transform.localScale.y)) * 0.35f;

            Vector2 forward = transform.right;
            Vector2 side = transform.up;
            Vector2 centerOrigin = _rb.position + forward * (halfLength + 0.04f);

            // Tembakkan 3 ray paralel di bumper depan (tengah, kiri, kanan) agar kendaraan saat berbelok tetap terdeteksi
            Vector2[] rayOrigins =
            {
                centerOrigin,
                centerOrigin + side * bumperHalfWidth,
                centerOrigin - side * bumperHalfWidth
            };

            for (int r = 0; r < rayOrigins.Length; r++)
            {
                RaycastHit2D[] hits = Physics2D.RaycastAll(rayOrigins[r], forward, _frontSensorDistance);
                foreach (RaycastHit2D hit in hits)
                {
                    if (hit.collider == null || hit.collider == _bodyCollider || hit.collider.isTrigger)
                    {
                        continue;
                    }

                    CarController otherCar = hit.collider.GetComponent<CarController>();
                    float minAlign = IsPriorityAmbulance ? 0.88f : 0.35f;
                    if (otherCar != null && !otherCar.IsDisposed && Vector2.Dot(forward, otherCar.transform.right) > minAlign)
                    {
                        if (IsPriorityAmbulance)
                        {
                            if (_ignoredOvertakeColliders.Contains(hit.collider))
                            {
                                continue;
                            }

                            // Pastikan kendaraan benar-benar sejajar di lajur yang sama (bukan lajur sebelah)
                            float lateralOffset = Mathf.Abs(Vector2.Dot(side, (Vector2)otherCar.transform.position - _rb.position));
                            if (lateralOffset > 0.30f)
                            {
                                continue;
                            }
                        }

                        if (hit.distance < closestDistance)
                        {
                            closestDistance = hit.distance;
                            closestCar = otherCar;
                        }
                    }
                }
            }

            return closestCar != null;
        }

        private IEnumerator PatienceRoutine()
        {
            while (!_isDisposed)
            {
                if (_isStopped)
                {
                    _remainingPatience -= Time.deltaTime;
                    float ratio = Mathf.Clamp01(_remainingPatience / _maxPatienceSeconds);
                    UpdatePatienceVisual(showBar: ratio < 0.98f);

                    if (!_hasHonked && ratio <= _honkThresholdRatio)
                    {
                        _hasHonked = true;
                        Debug.Log($"[CarController] {name} membunyikan klakson (kesabaran tersisa {Mathf.RoundToInt(ratio * 100)}%).");
                        OnAnyVehicleHonked?.Invoke(this);
                    }

                    if (_remainingPatience <= 0f)
                    {
                        _isDisposed = true;
                        _rb.linearVelocity = Vector2.zero;
                        if (_bodyCollider != null)
                        {
                            _bodyCollider.enabled = false;
                        }

                        Debug.LogWarning($"[CarController] {name} kehabisan kesabaran! (-1 Nyawa)");
                        OnAnyVehiclePatienceExpired?.Invoke(this);
                        yield return FlashAndDestroyRoutine();
                        yield break;
                    }
                }

                yield return null;
            }
        }

        private IEnumerator TurnSignalBlinkRoutine()
        {
            WaitForSeconds blinkDelay = new WaitForSeconds(0.35f);
            bool isOn = false;

            while (!_isDisposed && _waypoints != null && _currentWaypointIndex < _waypoints.Count - 1)
            {
                isOn = !isOn;
                SetSignalsVisible(
                    _turnIntent == TurnIntent.Left && isOn,
                    _turnIntent == TurnIntent.Right && isOn
                );
                yield return blinkDelay;
            }

            SetSignalsVisible(false, false);
        }

        private IEnumerator FlashAndDestroyRoutine()
        {
            WaitForSeconds flashInterval = new WaitForSeconds(0.1f);
            for (int i = 0; i < 4; i++)
            {
                if (_bodyRenderer != null)
                {
                    _bodyRenderer.color = (i % 2 == 0) ? Color.red : _defaultBodyColor;
                }
                yield return flashInterval;
            }

            Destroy(gameObject);
        }

        private void UpdatePatienceVisual(bool showBar)
        {
            if (_patienceBarRoot != null)
            {
                _patienceBarRoot.SetActive(showBar);
            }

            if (!showBar || _patienceFillTransform == null)
            {
                return;
            }

            float ratio = Mathf.Clamp01(_remainingPatience / _maxPatienceSeconds);
            Vector3 scale = _patienceFillTransform.localScale;
            scale.x = ratio;
            _patienceFillTransform.localScale = scale;

            if (_patienceFillRenderer != null)
            {
                if (ratio > 0.5f)
                {
                    _patienceFillRenderer.color = new Color(0.26f, 0.78f, 0.34f, 1f);
                }
                else if (ratio > 0.25f)
                {
                    _patienceFillRenderer.color = new Color(0.98f, 0.76f, 0.18f, 1f);
                }
                else
                {
                    _patienceFillRenderer.color = new Color(0.92f, 0.24f, 0.22f, 1f);
                }
            }
        }

        private void SetSignalsVisible(bool leftOn, bool rightOn)
        {
            if (_leftSignalRenderer != null)
            {
                _leftSignalRenderer.enabled = leftOn;
            }

            if (_rightSignalRenderer != null)
            {
                _rightSignalRenderer.enabled = rightOn;
            }
        }

        private void CreateSirenLights(Sprite baseSprite)
        {
            if (baseSprite == null || _leftSirenRenderer != null)
            {
                return;
            }

            Transform parent = _visualPivot != null ? _visualPivot : transform;
            _leftSirenRenderer = CreateSirenDot("SirenRed", new Vector3(0.05f, 0.11f, 0f), new Color(1f, 0.12f, 0.12f, 1f), baseSprite, parent);
            _rightSirenRenderer = CreateSirenDot("SirenBlue", new Vector3(0.05f, -0.11f, 0f), new Color(0.12f, 0.55f, 1f, 1f), baseSprite, parent);
        }

        private SpriteRenderer CreateSirenDot(string objName, Vector3 localPos, Color color, Sprite sprite, Transform parent)
        {
            GameObject dot = new GameObject(objName);
            dot.transform.SetParent(parent, false);
            dot.transform.localPosition = localPos;
            dot.transform.localScale = new Vector3(0.16f, 0.16f, 1f);

            SpriteRenderer sr = dot.AddComponent<SpriteRenderer>();
            sr.sprite = sprite;
            sr.color = color;
            sr.sortingOrder = 15;
            return sr;
        }

        private void EnsureVisualPivot()
        {
            if (_visualPivot != null)
            {
                return;
            }

            GameObject pivotObj = new GameObject("VisualPivot");
            pivotObj.transform.SetParent(transform, false);
            pivotObj.transform.localPosition = Vector3.zero;
            _visualPivot = pivotObj.transform;

            for (int i = transform.childCount - 1; i >= 0; i--)
            {
                Transform child = transform.GetChild(i);
                if (child != _visualPivot)
                {
                    child.SetParent(_visualPivot, true);
                }
            }
        }

        private void IgnoreVehicleForOvertake(Collider2D otherCollider)
        {
            if (otherCollider == null || _bodyCollider == null || _ignoredOvertakeColliders.Contains(otherCollider))
            {
                return;
            }

            Physics2D.IgnoreCollision(_bodyCollider, otherCollider, true);
            _ignoredOvertakeColliders.Add(otherCollider);
            Debug.Log($"[CarController] Ambulans menyalip {otherCollider.name}!");
        }

        private void CleanupPassedOvertakes()
        {
            if (_bodyCollider == null || _ignoredOvertakeColliders.Count == 0)
            {
                return;
            }

            Vector2 forward = transform.right;
            for (int i = _ignoredOvertakeColliders.Count - 1; i >= 0; i--)
            {
                Collider2D col = _ignoredOvertakeColliders[i];
                if (col == null || !col.enabled)
                {
                    _ignoredOvertakeColliders.RemoveAt(i);
                    continue;
                }

                Vector2 toOther = (Vector2)col.transform.position - _rb.position;
                float forwardDot = Vector2.Dot(forward, toOther);
                // Pulihkan collision hanya setelah seluruh bodi Truk/Mobil benar-benar terlewati di belakang (-1.35 unit)
                if (forwardDot < -1.35f || toOther.sqrMagnitude > 4.0f)
                {
                    Physics2D.IgnoreCollision(_bodyCollider, col, false);
                    _ignoredOvertakeColliders.RemoveAt(i);
                }
            }
        }

        private void RestoreAllOvertakeCollisions()
        {
            if (_bodyCollider == null)
            {
                _ignoredOvertakeColliders.Clear();
                return;
            }

            for (int i = _ignoredOvertakeColliders.Count - 1; i >= 0; i--)
            {
                Collider2D col = _ignoredOvertakeColliders[i];
                if (col != null)
                {
                    Physics2D.IgnoreCollision(_bodyCollider, col, false);
                }
            }

            _ignoredOvertakeColliders.Clear();
        }

        private void UpdateOvertakeVisualOffset()
        {
            if (_visualPivot == null)
            {
                return;
            }

            bool isPassingVehicle = false;
            for (int i = 0; i < _ignoredOvertakeColliders.Count; i++)
            {
                Collider2D col = _ignoredOvertakeColliders[i];
                if (col != null && Vector2.Distance(col.transform.position, _rb.position) < 1.65f)
                {
                    isPassingVehicle = true;
                    break;
                }
            }

            float targetOffsetY = isPassingVehicle ? -0.36f : 0f;
            Vector3 localPos = _visualPivot.localPosition;
            localPos.y = Mathf.MoveTowards(localPos.y, targetOffsetY, 3.2f * Time.fixedDeltaTime);
            _visualPivot.localPosition = localPos;
        }

        private void SetSirenVisible(bool redOn, bool blueOn)
        {
            if (_leftSirenRenderer != null) _leftSirenRenderer.enabled = redOn;
            if (_rightSirenRenderer != null) _rightSirenRenderer.enabled = blueOn;
        }

        private IEnumerator SirenBlinkRoutine()
        {
            WaitForSeconds sirenDelay = new WaitForSeconds(0.18f);
            bool redPhase = true;
            while (!_isDisposed)
            {
                SetSirenVisible(redPhase, !redPhase);
                redPhase = !redPhase;
                yield return sirenDelay;
            }
            SetSirenVisible(false, false);
        }

        private void HandleCrash()
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            _isStopped = false;
            _rb.linearVelocity = Vector2.zero;

            if (_bodyCollider != null)
            {
                _bodyCollider.enabled = false;
            }

            if (_patienceCoroutine != null) StopCoroutine(_patienceCoroutine);
            if (_signalCoroutine != null) StopCoroutine(_signalCoroutine);
            if (_sirenCoroutine != null) StopCoroutine(_sirenCoroutine);
            SetSignalsVisible(false, false);
            SetSirenVisible(false, false);

            StartCoroutine(FlashAndDestroyRoutine());
        }

        private void OnCollisionEnter2D(Collision2D collision)
        {
            if (_isDisposed)
            {
                return;
            }

            CarController otherCar = collision.collider.GetComponent<CarController>();
            if (otherCar == null || otherCar.IsDisposed)
            {
                return;
            }

            Debug.LogWarning($"[CarController] TABRAKAN! {name} menabrak {otherCar.name}!");

            HandleCrash();
            otherCar.HandleCrash();
            OnAnyVehicleCrashed?.Invoke(this);
        }

        private void OnTriggerEnter2D(Collider2D other)
        {
            StopZone stopZone = other.GetComponent<StopZone>();
            if (stopZone != null)
            {
                _activeStopZone = stopZone;
            }
        }

        private void OnTriggerExit2D(Collider2D other)
        {
            StopZone stopZone = other.GetComponent<StopZone>();
            if (_activeStopZone != null && stopZone == _activeStopZone)
            {
                _activeStopZone = null;
            }
        }

        private void OnDrawGizmosSelected()
        {
            if (_bodyCollider == null)
            {
                _bodyCollider = GetComponent<BoxCollider2D>();
            }

            if (_bodyCollider == null)
            {
                return;
            }

            float halfLength = (_bodyCollider.size.x * Mathf.Abs(transform.localScale.x)) * 0.5f;
            Vector3 start = transform.position + transform.right * (halfLength + 0.04f);
            Vector3 end = start + transform.right * _frontSensorDistance;

            Gizmos.color = Color.yellow;
            Gizmos.DrawLine(start, end);
        }
    }
}
