using UnityEngine;

public class Pickup : MonoBehaviour
{
    [Header("Effects")]
    [SerializeField] private GameObject particleEffectPrefab;

    [Header("Motion Settings")]
    [SerializeField] private float rotationSpeed = 100f;
    [SerializeField] private float bobbingAmount = 0.1f;
    [SerializeField] private float bobbingSpeed = 1f;

    private Vector3 startPosition;
    private float timer;

    void Start()
    {

        startPosition = transform.position;
    }

    void Update()
    {

        transform.Rotate(Vector3.up, rotationSpeed * Time.deltaTime, Space.World);

        timer += Time.deltaTime * bobbingSpeed;
        float newY = startPosition.y + Mathf.Sin(timer) * bobbingAmount;
        transform.position = new Vector3(transform.position.x, newY, transform.position.z);
    }

    void OnTriggerEnter(Collider other)
    {

        if (other.CompareTag("Player"))
        {

            if (particleEffectPrefab != null)
            {
                Instantiate(particleEffectPrefab, transform.position, Quaternion.identity);
            }

            Destroy(gameObject);

        }
    }
}
